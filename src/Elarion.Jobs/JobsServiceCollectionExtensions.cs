using Elarion.Abstractions.Hosting;
using Elarion.Abstractions.Jobs;
using Elarion.Abstractions.Queues;
using Elarion.Abstractions.Serialization;
using Elarion.Abstractions.Stores;
using Elarion.Abstractions.Substitution;
using Elarion.ConfigurationSections;
using Elarion.Jobs;
using Elarion.Jobs.Migrations;
using Elarion.Jobs.Migrations.Catalog;
using Elarion.Migrations;
using Elarion.Sql.Stores;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;

// A registration extension lives in the namespace of the type it extends (ADR-0189).
// ReSharper disable once CheckNamespace
namespace Microsoft.Extensions.DependencyInjection;

/// <summary>Registers the durable job store and its worker on the SQL session (ADR-0221, ADR-0145).</summary>
public static class JobsServiceCollectionExtensions {
    /// <summary>
    /// Registers <see cref="IJobs"/> on the scope's SQL session, the jobs as consumers of the queue, and the migration stream
    /// that creates the job tables. A host with a SQL database that references <c>Elarion.Jobs</c> gets this from the
    /// composition entry as soon as something uses jobs.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="configure">
    /// The options from code. The section <c>Elarion:Jobs</c> (<see cref="JobsOptions.SectionName"/>) of the host's configuration wins
    /// over them, and is read again when it changes.
    /// </param>
    /// <returns>The same service collection for chaining.</returns>
    /// <remarks>
    /// The host registers its PostgreSQL or SQLite database for the SQL session, with or without EF Core contexts on it,
    /// and runs the migration plan, which picks up the stream <c>Elarion.Jobs</c>. A job is a message of the queue, so this
    /// registers the queues too; <c>Elarion:Queues:RunWorker</c> keeps a node from running jobs. The application's command
    /// line gets <c>jobs status</c>, which reports what waits and the stored names the build does not know (<c>dotnet run --
    /// jobs status</c>). Safe to call twice: each call adds its options. An <see cref="IJobs"/> of its own that the host
    /// registered before stays, and this adds nothing beside it.
    /// </remarks>
    public static IServiceCollection AddElarionJobs(this IServiceCollection services, Action<JobsOptions>? configure = null) {
        ArgumentNullException.ThrowIfNull(services);
        SectionOptions.Add<JobsOptions>(services, JobsOptions.SectionName, static (options, section) => options.ReadFrom(section), configure);
        if (services.Any(static d => d.ServiceType == typeof(IJobs)) && services.All(static d => d.ServiceType != typeof(SqlJobs))) return services;

        services.AddElarionJson();
        services.AddElarionJobContext();
        services.TryAddSingleton(TimeProvider.System);
        // A job is a message (ADR-0275).
        services.AddElarionQueues();
        services.TryAddSingleton<JobRetryPolicies>();
        services.TryAddSingleton<JobEndings>();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IQueueHandlerSource, JobConsumers>());
        services.TryAddScoped<JobsCommitted>();
        // Spec 0082, FR-028: the client event of every change of a job, sent after its commit; off in a host without
        // client events or without the Jobs module's topic (FR-045).
        services.TryAddSingleton<JobChangeFeed>();
        services.TryAddScoped<SqlJobs>();
        services.TryAddScoped<IJobs>(static sp => sp.GetRequiredService<SqlJobs>());
        services.TryAddScoped<IJobStore>(static sp => sp.GetRequiredService<SqlJobs>());
        services.TryAddSingleton<JobParents>();
        // jobs status describes a store's schedules as ISchedules lists them, from rows it read itself.
        services.TryAddScoped<SqlSchedules>();
        services.TryAddScoped<ISchedules>(static sp => sp.GetRequiredService<SqlSchedules>());
        // The Jobs module's reads beyond IJobs (spec 0082), and the audit scope its changes write into: inactive, and
        // written to in vain, in a host without an audit trail.
        services.TryAddScoped<JobBrowser>();
        services.TryAddScoped<JobQueues>();
        services.AddElarionAuditing();
        // A schedule's placeholders resolve through the source [NodeTimer] resolves through (spec 0069, FR-005).
        services.TryAddSingleton<IVariableSource>(static sp =>
            sp.GetService<IConfiguration>() is { } configuration ? new ConfigurationVariableSource(configuration) : EmptyVariables.Instance);
        // The test support's list and drain (FR-049); nothing resolves it outside a test.
        services.TryAddSingleton<IJobTestSupport>(static sp => new JobTestSupport(sp));

        StoreDatabase.AddStream(services, JobsMigrations.Stream);
        if (services.All(static d => d.ServiceType != typeof(JobsMigrationMarker))) {
            services.AddSingleton<JobsMigrationMarker>();
            services.AddCodeMigration<JobTablesMigration>();
            services.AddCodeMigration<JobParentAndTraceMigration>();
            services.AddCodeMigration<JobsWithoutTenantMigration>();
        }

        // Spec 0070, FR-009: a host that keeps several stores (its loop across them is registered by now, as the composition
        // registers the stores first) keeps the jobs of the whole application in its own store, with tables of their own. A host with one database registers nothing more.
        if (services.Any(static d => d.ServiceType == typeof(IStoreLoop))
            && services.All(static d => d.ServiceType != typeof(JobsOwnStoreTables))) {
            services.AddSingleton<JobsOwnStoreTables>();
            StoreDatabase.AddStream(services, JobsCatalogMigrations.Stream);
            services.AddCodeMigration<JobsCatalogTablesMigration>();
            services.AddCodeMigration<JobsCatalogParentAndTraceMigration>();
            services.AddCodeMigration<JobsCatalogWithoutTenantMigration>();
        }

        // jobs status on the application's command line (spec 0082): what waits, and what the build does not know.
        if (!services.Any(static d => d.ServiceType == typeof(IElarionCommand) && ReferenceEquals(d.ImplementationInstance, JobCommands.Instance)))
            services.AddSingleton<IElarionCommand>(JobCommands.Instance);

        // Looks at the queue's options itself: a node that runs no messages starts no schedule either.
        services.TryAddSingleton<JobUpkeep>();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IHostedService, JobUpkeep>(
            static sp => sp.GetRequiredService<JobUpkeep>()));

        return services;
    }

    // Registers the migration step once, however often AddElarionJobs is called.
    private sealed class JobsMigrationMarker;
}
