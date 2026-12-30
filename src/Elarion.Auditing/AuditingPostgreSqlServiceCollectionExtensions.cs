using Elarion.Abstractions.Auditing;
using Elarion.Abstractions.Stores;
using Elarion.Auditing.PostgreSql;
using Elarion.Auditing.PostgreSql.Migrations;
using Elarion.Auditing.PostgreSql.Migrations.Catalog;
using Elarion.Auditing.PostgreSql.Sealing;
using Elarion.Auditing.PostgreSql.Sealing.Catalog;
using Elarion.Migrations;
using Elarion.Sql.Stores;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;

// A registration extension lives in the namespace of the type it extends (ADR-0189).
// ReSharper disable once CheckNamespace
namespace Microsoft.Extensions.DependencyInjection;

/// <summary>Wires the durable audit trail on the SQL session (ADR-0045, ADR-0145).</summary>
public static class AuditingPostgreSqlServiceCollectionExtensions {
    /// <summary>
    /// Registers the durable <see cref="IAuditTrail"/>, its <see cref="IAuditTrailReader"/>, the audit building blocks it writes for (the scoped audit
    /// scope and the decorators' services), the migration stream <c>Elarion.Auditing</c>, which creates
    /// <c>elarion_audit_log</c>, and — when <see cref="AuditRetentionOptions.RetainFor"/> is set — the retention purge
    /// worker.
    /// </summary>
    /// <remarks>
    /// The host registers its PostgreSQL database for the SQL session (<c>AddElarionPostgreSql</c>), with or without EF
    /// Core contexts on it, and runs the migration plan (<c>AddElarionMigrations</c>). Handlers opt in with
    /// <c>[Auditable]</c> or <c>[assembly: ElarionAuditDefaults]</c>. A record carries the action, the resource, and the
    /// changes and details the handler added (<see cref="IAuditScope.AddChange"/>).
    /// </remarks>
    /// <param name="services">The service collection.</param>
    /// <param name="configure">
    /// Configures the opt-in retention; records are kept forever by default. A repeated call changes the same options.
    /// </param>
    /// <returns>The same service collection for chaining.</returns>
    public static IServiceCollection AddElarionPostgreSqlAuditing(
        this IServiceCollection services,
        Action<AuditRetentionOptions>? configure = null) {
        ArgumentNullException.ThrowIfNull(services);

        services.AddElarionAuditing();

        // The composition's default and the host configure one instance, whichever comes first.
        if (services.LastOrDefault(static d => d.ServiceType == typeof(AuditRetentionOptions))?.ImplementationInstance
            is not AuditRetentionOptions options)
            services.AddSingleton(options = new AuditRetentionOptions());
        configure?.Invoke(options);
        services.TryAddSingleton(TimeProvider.System);

        services.TryAddScoped<AuditStores>();
        services.TryAddScoped<IAuditTrail, PostgreSqlAuditTrail>();
        // A trail of the application's own is read by a reader of its own: this one would read an empty table.
        if (services.Any(static d => d.ServiceType == typeof(IAuditTrail) && d.ImplementationType == typeof(PostgreSqlAuditTrail)))
            services.TryAddScoped<IAuditTrailReader, PostgreSqlAuditTrailReader>();

        if (options.RetainFor is not null)
            services.TryAddEnumerable(ServiceDescriptor.Singleton<IHostedService, AuditRetentionService>());

        StoreDatabase.AddStream(services, AuditMigrations.Stream);
        services.AddCodeMigration<AuditLogTableMigration>();
        services.AddCodeMigration<AuditLogTenantMigration>();
        services.AddCodeMigration<AuditLogTenantIndexMigration>();
        services.AddCodeMigration<AuditLogWithoutTenantMigration>();
        return services.AddOwnStore();
    }

    /// <summary>
    /// Seals the durable audit trail (ADR-0229), so that a change to it shows: a worker gathers the records written
    /// since the last seal into a signed seal that carries the signature of the seal before it, and
    /// <see cref="IAuditTrailVerifier"/> finds a record or a seal that was changed, removed or added. Registers the
    /// migration stream <c>Elarion.Auditing.Sealing</c>, which adds the seal's number to <c>elarion_audit_log</c> and
    /// creates <c>elarion_audit_seals</c>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Call it beside the audit trail's registration (<c>AddElarionPostgreSqlAuditing</c>, or the composition's own).
    /// The seals are signed with a key that is not in the database: name it with
    /// <see cref="AuditSealOptions.SignWith"/>, or register an <see cref="IAuditSealSigner"/> before this call to sign
    /// in a key management service. A host with neither does not start.
    /// </para>
    /// <para>
    /// With retention on (<see cref="AuditRetentionOptions.RetainFor"/>), the purge removes the records of whole seals
    /// and records that in the chain, so a purged trail still verifies. A record no seal covers yet is not protected:
    /// <see cref="AuditSealOptions.Interval"/> is that window.
    /// </para>
    /// </remarks>
    /// <param name="services">The service collection.</param>
    /// <param name="configure">Names the keys and, where the defaults do not fit, the interval and the batch size.</param>
    /// <returns>The same service collection for chaining.</returns>
    public static IServiceCollection AddElarionAuditSealing(
        this IServiceCollection services,
        Action<AuditSealOptions>? configure = null) {
        ArgumentNullException.ThrowIfNull(services);

        var options = new AuditSealOptions();
        configure?.Invoke(options);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(options.Interval, TimeSpan.Zero, nameof(options.Interval));
        ArgumentOutOfRangeException.ThrowIfLessThan(options.BatchSize, 1, nameof(options.BatchSize));
        services.TryAddSingleton(options);

        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<IAuditSealSigner, HmacAuditSealSigner>();
        services.TryAddSingleton<AuditSealer>();
        services.TryAddScoped<IAuditTrailVerifier, PostgreSqlAuditTrailVerifier>();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IHostedService, AuditSealService>());

        StoreDatabase.AddStream(services, AuditSealMigrations.Stream);
        services.AddCodeMigration<AuditSealTableMigration>();
        return services.AddOwnStore();
    }

    /// <summary>
    /// The trail of the application's own store (spec 0164, FR-002), on a host that keeps a store per tenant and has
    /// registered its stores by now: the tables of the calls in no tenant and, when the host seals, their chain. Both
    /// registrations call it, so either may come first.
    /// </summary>
    private static IServiceCollection AddOwnStore(this IServiceCollection services) {
        if (services.All(static d => d.ServiceType != typeof(IStoreLoop))
            || services.All(static d => !ReferenceEquals(d.ImplementationInstance, AuditMigrations.Stream)))
            return services;

        services.TryAddSingleton<AuditOwnStoreTables>();
        StoreDatabase.AddStream(services, AuditCatalogMigrations.Stream);
        services.AddCodeMigration<AuditCatalogLogTableMigration>();
        services.AddCodeMigration<AuditCatalogLogWithoutTenantMigration>();
        if (services.Any(static d => ReferenceEquals(d.ImplementationInstance, AuditSealMigrations.Stream))) {
            StoreDatabase.AddStream(services, AuditSealCatalogMigrations.Stream);
            services.AddCodeMigration<AuditSealCatalogTableMigration>();
        }

        return services;
    }
}
