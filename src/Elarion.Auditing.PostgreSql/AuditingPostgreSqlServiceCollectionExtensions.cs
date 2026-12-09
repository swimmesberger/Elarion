using Elarion.Abstractions.Auditing;
using Elarion.Auditing.PostgreSql;
using Elarion.Auditing.PostgreSql.Migrations;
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
    /// Registers the durable <see cref="IAuditTrail"/>, the audit building blocks it writes for (the scoped audit
    /// scope and the decorators' services), the migration stream <c>Elarion.Auditing</c>, which creates
    /// <c>elarion_audit_log</c>, and — when <see cref="AuditRetentionOptions.RetainFor"/> is set — the retention purge
    /// worker.
    /// </summary>
    /// <remarks>
    /// The host registers its PostgreSQL database for the SQL session (<c>AddElarionPostgreSql</c>), with or without EF
    /// Core contexts on it, and runs the migration plan (<c>AddElarionMigrations</c>). Handlers opt in with
    /// <c>[Auditable]</c> or <c>[assembly: ElarionAuditDefaults]</c>. Field-level changes of <c>[Audited]</c> EF Core
    /// entities come from <c>AddElarionAuditChangeCapture&lt;TDbContext&gt;()</c> in
    /// <c>Elarion.Auditing.EntityFrameworkCore</c>; without it a record carries the action, the resource and the
    /// details the handler added.
    /// </remarks>
    /// <param name="services">The service collection.</param>
    /// <param name="configure">Configures the opt-in retention; records are kept forever by default.</param>
    /// <returns>The same service collection for chaining.</returns>
    public static IServiceCollection AddElarionPostgreSqlAuditing(
        this IServiceCollection services,
        Action<AuditRetentionOptions>? configure = null) {
        ArgumentNullException.ThrowIfNull(services);

        services.AddElarionAuditing();

        var options = new AuditRetentionOptions();
        configure?.Invoke(options);
        services.TryAddSingleton(options);

        services.TryAddScoped<IAuditTrail, PostgreSqlAuditTrail>();

        if (options.RetainFor is not null)
            services.TryAddEnumerable(ServiceDescriptor.Singleton<IHostedService, AuditRetentionService>());

        StoreDatabase.AddStream(services, AuditMigrations.Stream);
        services.AddCodeMigration<AuditLogTableMigration>();
        return services;
    }
}
