using Elarion.Abstractions.Scheduling;
using Elarion.Migrations;
using Elarion.Scheduling.PostgreSql;
using Elarion.Scheduling.PostgreSql.Migrations;
using Elarion.Sql.Stores;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;

// A registration extension lives in the namespace of the type it extends (ADR-0189).
// ReSharper disable once CheckNamespace
namespace Microsoft.Extensions.DependencyInjection;

/// <summary>Registers the PostgreSQL cross-instance scheduler coordination on the SQL session (ADR-0145).</summary>
public static class SchedulerPostgreSqlServiceCollectionExtensions {
    /// <summary>
    /// Replaces the local (single-node) occurrence coordinator with the PostgreSQL claims coordinator, so recurring
    /// jobs on a multi-node deployment execute each occurrence on exactly one node (ADR-0025), and registers the
    /// claim-retention purge worker and the migration stream <c>Elarion.Scheduling</c> that creates
    /// <c>elarion_scheduler_claims</c>. Compose with <c>AddElarionScheduler</c> (either order).
    /// </summary>
    /// <remarks>
    /// The host registers its PostgreSQL database for the SQL session (<c>AddElarionPostgreSql</c>), with or without EF
    /// Core contexts on it, and runs the migration plan (<c>AddElarionMigrations</c>). A window claim uses
    /// <c>pg_advisory_xact_lock</c> and every claim <c>ON CONFLICT</c>.
    /// </remarks>
    /// <param name="services">The service collection.</param>
    /// <param name="configure">Optional configuration of <see cref="SchedulerClaimsOptions"/>.</param>
    /// <returns>The same service collection for chaining.</returns>
    public static IServiceCollection AddElarionPostgreSqlSchedulerClaims(
        this IServiceCollection services,
        Action<SchedulerClaimsOptions>? configure = null) {
        ArgumentNullException.ThrowIfNull(services);

        var options = new SchedulerClaimsOptions();
        configure?.Invoke(options);

        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton(options);

        // Replace (not TryAdd) so this call is authoritative regardless of whether AddElarionScheduler
        // registered the local default first.
        services.RemoveAll<IScheduledOccurrenceCoordinator>();
        services.AddSingleton<IScheduledOccurrenceCoordinator, PostgreSqlScheduledOccurrenceCoordinator>();

        services.TryAddEnumerable(ServiceDescriptor.Singleton<IHostedService, SchedulerClaimPurgeService>());

        StoreDatabase.AddStream(services, SchedulerClaimsMigrations.Stream);
        services.AddCodeMigration<SchedulerClaimsTableMigration>();

        return services;
    }
}
