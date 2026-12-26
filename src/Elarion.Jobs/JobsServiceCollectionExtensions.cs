using Elarion.Abstractions.Hosting;
using Elarion.Abstractions.Jobs;
using Elarion.Abstractions.Messaging;
using Elarion.Abstractions.MultiTenancy;
using Elarion.Abstractions.Serialization;
using Elarion.Abstractions.Substitution;
using Elarion.Jobs;
using Elarion.Jobs.Migrations;
using Elarion.Jobs.Migrations.Catalog;
using Elarion.Migrations;
using Elarion.Sql.Stores;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

// A registration extension lives in the namespace of the type it extends (ADR-0189).
// ReSharper disable once CheckNamespace
namespace Microsoft.Extensions.DependencyInjection;

/// <summary>Registers the durable job store and its worker on the SQL session (ADR-0221, ADR-0145).</summary>
public static class JobsServiceCollectionExtensions {
    /// <summary>
    /// Registers <see cref="IJobs"/> on the scope's SQL session, the job worker, and the migration stream that creates
    /// the job tables, and the <see cref="IIntegrationEventBus"/> that delivers an integration event as one job per consumer
    /// unless the host registered another. A host with a SQL database that references <c>Elarion.Jobs</c> gets this from the composition entry.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="configuration">
    /// The host's configuration; the section <c>Elarion:Jobs</c> (<see cref="JobsOptions.SectionName"/>) is read on top of
    /// <paramref name="configure"/>, and read again when it changes.
    /// </param>
    /// <param name="configure">The options from code.</param>
    /// <returns>The same service collection for chaining.</returns>
    /// <remarks>
    /// The host registers its PostgreSQL or SQLite database for the SQL session, with or without EF Core contexts on it,
    /// and runs the migration plan, which picks up the stream <c>Elarion.Jobs</c> and creates <c>elarion_jobs</c> and
    /// <c>elarion_job_workers</c>. Set <see cref="JobsOptions.RunWorker"/> to <see langword="false"/> on a node that only
    /// enqueues. On PostgreSQL such a node wakes the workers of the other nodes after it committed a due job
    /// (<see cref="JobsOptions.WakeOtherNodes"/>). The application's command line gets <c>jobs status</c>, which reports
    /// what waits and the stored names the build does not know (<c>dotnet run -- jobs status</c>).
    /// </remarks>
    public static IServiceCollection AddElarionJobs(
        this IServiceCollection services,
        IConfiguration? configuration = null,
        Action<JobsOptions>? configure = null) {
        ArgumentNullException.ThrowIfNull(services);

        var section = configuration?.GetSection(JobsOptions.SectionName);
        var options = services.AddOptions<JobsOptions>();
        if (configure is not null) options.Configure(configure);
        if (section is not null) {
            // Configuration wins over code, so an operator changes a limit without a release.
            options.Configure(o => o.ReadFrom(section));
            services.AddSingleton<IOptionsChangeTokenSource<JobsOptions>>(new JobsOptionsChangeTokenSource(section));
        }

        services.AddElarionJson();
        services.AddElarionJobContext();
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton(JobTimings.Default);
        services.TryAddSingleton<JobWakeUp>();
        // Spec 0073: a commit of a due job that this node cannot start wakes the other nodes, where the database carries
        // hints (ISqlHints, PostgreSQL); the participant holds the jobs of a transaction until it commits.
        services.TryAddSingleton<JobHints>();
        services.TryAddScoped<JobsCommitted>();
        // Spec 0082, FR-028: the client event of every change of a job, sent after its commit; off in a host without
        // client events or without the Jobs module's topic (FR-045).
        services.TryAddSingleton<JobChangeFeed>();
        services.TryAddScoped<SqlJobs>();
        services.TryAddScoped<IJobs>(static sp => sp.GetRequiredService<SqlJobs>());
        services.TryAddScoped<IJobStore>(static sp => sp.GetRequiredService<SqlJobs>());
        services.TryAddSingleton<JobEnds>();
        // Spec 0104: an integration event is delivered as one job per consumer, unless the host registered another bus.
        services.TryAddSingleton<EventJobs>();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IJobDescriptorSource, EventJobs>(
            static sp => sp.GetRequiredService<EventJobs>()));
        services.TryAddScoped<IIntegrationEventBus, JobIntegrationEventBus>();
        // jobs status describes a store's schedules as ISchedules lists them, from rows it read itself.
        services.TryAddScoped<SqlSchedules>();
        services.TryAddScoped<ISchedules>(static sp => sp.GetRequiredService<SqlSchedules>());
        // The Jobs module's reads beyond IJobs (spec 0082), and the audit scope its changes write into: inactive, and
        // written to in vain, in a host without an audit trail.
        services.TryAddScoped<JobBrowser>();
        services.TryAddScoped<JobQueues>();
        services.AddElarionAuditing();
        // A schedule's placeholders resolve through the source [NodeTimer] resolves through (spec 0069, FR-005).
        if (configuration is not null) services.TryAddSingleton<IVariableSource>(new ConfigurationVariableSource(configuration));
        // The test support's list and drain (FR-049); nothing resolves it outside a test.
        services.TryAddSingleton<IJobTestSupport>(static sp => new JobTestSupport(sp));

        StoreDatabase.AddStream(services, JobsMigrations.Stream);
        if (services.All(static d => d.ServiceType != typeof(JobsMigrationMarker))) {
            services.AddSingleton<JobsMigrationMarker>();
            services.AddCodeMigration<JobsTableMigration>();
            services.AddCodeMigration<JobSchedulesMigration>();
            services.AddCodeMigration<JobOnceMigration>();
            services.AddCodeMigration<JobStateIndexMigration>();
            services.AddCodeMigration<JobQueuePausesMigration>();
            services.AddCodeMigration<JobProgressMigration>();
            services.AddCodeMigration<JobParentMigration>();
            services.AddCodeMigration<JobPostponementMigration>();
            services.AddCodeMigration<JobRoleMigration>();
            services.AddCodeMigration<JobOrderMigration>();
        }

        // Spec 0070, FR-009: a host that keeps a store per tenant (its loop across stores is registered by now, as the
        // composition registers tenancy first) keeps the jobs of the whole application in the catalog, with tables of
        // their own. A host with one database registers nothing more.
        if (services.Any(static d => d.ServiceType == typeof(IStoreLoop))
            && services.All(static d => d.ServiceType != typeof(JobsOwnStoreTables))) {
            services.AddSingleton<JobsOwnStoreTables>();
            StoreDatabase.AddStream(services, JobsCatalogMigrations.Stream);
            services.AddCodeMigration<JobsCatalogTablesMigration>();
            services.AddCodeMigration<JobsCatalogStateIndexMigration>();
            services.AddCodeMigration<JobsCatalogQueuePausesMigration>();
            services.AddCodeMigration<JobsCatalogProgressMigration>();
            services.AddCodeMigration<JobsCatalogParentMigration>();
            services.AddCodeMigration<JobsCatalogPostponementMigration>();
            services.AddCodeMigration<JobsCatalogRoleMigration>();
            services.AddCodeMigration<JobsCatalogOrderMigration>();
        }

        // jobs status on the application's command line (spec 0082): what waits, and what the build does not know.
        if (!services.Any(static d => d.ServiceType == typeof(IElarionCommand) && ReferenceEquals(d.ImplementationInstance, JobCommands.Instance)))
            services.AddSingleton<IElarionCommand>(JobCommands.Instance);

        // Read once: whether this node runs jobs is decided when the host starts.
        var initial = new JobsOptions();
        configure?.Invoke(initial);
        if (section is not null) initial.ReadFrom(section);
        if (initial.RunWorker && services.All(static d => d.ServiceType != typeof(JobWorker))) {
            services.AddSingleton<JobWorker>();
            services.AddHostedService(static sp => sp.GetRequiredService<JobWorker>());
        }

        return services;
    }

    // Registers the migration step once, however often AddElarionJobs is called.
    private sealed class JobsMigrationMarker;
}
