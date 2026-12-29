using Elarion.Abstractions.Idempotency;
using Elarion.Idempotency.PostgreSql;
using Elarion.Idempotency.PostgreSql.Migrations;
using Elarion.Migrations;
using Elarion.Sql.Stores;
using Microsoft.Extensions.DependencyInjection.Extensions;

// A registration extension lives in the namespace of the type it extends (ADR-0189).
// ReSharper disable once CheckNamespace
namespace Microsoft.Extensions.DependencyInjection;

/// <summary>
/// Wires the durable idempotency store on the SQL session (ADR-0145): it replaces the in-memory store with the
/// transactional one, runs the retention purge worker, and registers the migration stream that creates its table.
/// </summary>
public static class IdempotencyPostgreSqlServiceCollectionExtensions {
    /// <summary>
    /// Registers the durable idempotency store, its purge worker, and its migration stream <c>Elarion.Idempotency</c>.
    /// </summary>
    /// <remarks>
    /// The host registers its PostgreSQL database for the SQL session (<c>AddElarionPostgreSql</c>), with or without EF
    /// Core contexts on it, and runs the migration plan (<c>AddElarionMigrations</c>), which creates
    /// <c>elarion_idempotency_keys</c>. The claim runs in the unit of work's transaction, so a key commits with the
    /// command it guards. The inbox of a consumer whose events another bus than the job store delivers (ADR-0022) uses the same store.
    /// </remarks>
    /// <param name="services">The service collection.</param>
    /// <param name="configure">Configures the purge worker; a repeated call changes the same options.</param>
    /// <returns>The same service collection for chaining.</returns>
    public static IServiceCollection AddElarionPostgreSqlIdempotency(
        this IServiceCollection services,
        Action<IdempotencyPurgeOptions>? configure = null) {
        ArgumentNullException.ThrowIfNull(services);

        // Core defaults (scoped key accessor, dispatch-scope initializer, TimeProvider); then swap the store for the
        // transactional one. The unit of work is the SQL session the host registered with its database.
        services.AddElarionIdempotency();

        // The composition's default and the host configure one instance, whichever comes first.
        if (services.LastOrDefault(static d => d.ServiceType == typeof(IdempotencyPurgeOptions))?.ImplementationInstance
            is not IdempotencyPurgeOptions options)
            services.AddSingleton(options = new IdempotencyPurgeOptions());
        configure?.Invoke(options);

        services.RemoveAll<IIdempotencyStore>();
        services.AddScoped<IIdempotencyStore, PostgreSqlIdempotencyStore>();

        services.TryAddEnumerable(ServiceDescriptor.Singleton<Microsoft.Extensions.Hosting.IHostedService, IdempotencyKeyPurgeService>());

        StoreDatabase.AddStream(services, IdempotencyMigrations.Stream);
        services.AddCodeMigration<IdempotencyKeysTableMigration>();

        return services;
    }
}
