using Elarion.Abstractions.Hosting;
using Elarion.Abstractions.Jobs;
using Elarion.Abstractions.Messaging;
using Elarion.Abstractions.MultiTenancy;
using Elarion.Abstractions.Queues;
using Elarion.Abstractions.Serialization;
using Elarion.Abstractions.Substitution;
using Elarion.Jobs;
using Elarion.Jobs.Migrations;
using Elarion.Jobs.Migrations.Catalog;
using Elarion.Migrations;
using Elarion.Sql.Stores;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

// A registration extension lives in the namespace of the type it extends (ADR-0189).
// ReSharper disable once CheckNamespace
namespace Microsoft.Extensions.DependencyInjection;

/// <summary>Registers the durable job store and its worker on the SQL session (ADR-0221, ADR-0145).</summary>
public static class JobsServiceCollectionExtensions {
    /// <summary>
    /// Registers <see cref="IJobs"/> on the scope's SQL session, the jobs as consumers of the queue, and the migration stream
    /// that creates the job tables, and the <see cref="IIntegrationEventBus"/> that delivers an integration event as one job per consumer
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
    /// and runs the migration plan, which picks up the stream <c>Elarion.Jobs</c>. A job is a message of the queue: a host that
    /// did not register <c>AddElarionQueues</c> itself gets it here, with the section <c>Elarion:Queues</c>, whose
    /// <c>RunWorker</c> keeps a node from running jobs. The application's command line gets <c>jobs status</c>, which reports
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
        // A job is a message (ADR-0268): a host that registered the queue itself, with its own options, keeps it.
        if (services.All(static d => d.ServiceType != typeof(IQueueStore))) services.AddElarionQueues(configuration);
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
            services.AddCodeMigration<JobTablesMigration>();
        }

        // Spec 0070, FR-009: a host that keeps a store per tenant (its loop across stores is registered by now, as the
        // composition registers tenancy first) keeps the jobs of the whole application in the catalog, with tables of
        // their own. A host with one database registers nothing more.
        if (services.Any(static d => d.ServiceType == typeof(IStoreLoop))
            && services.All(static d => d.ServiceType != typeof(JobsOwnStoreTables))) {
            services.AddSingleton<JobsOwnStoreTables>();
            StoreDatabase.AddStream(services, JobsCatalogMigrations.Stream);
            services.AddCodeMigration<JobsCatalogTablesMigration>();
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
