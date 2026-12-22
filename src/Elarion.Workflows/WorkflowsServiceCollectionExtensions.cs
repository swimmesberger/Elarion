using Elarion.Abstractions.Hosting;
using Elarion.Abstractions.Workflows;
using Elarion.Abstractions.Jobs;
using Elarion.Jobs;
using Elarion.Sql.Stores;
using Elarion.Workflows;
using Elarion.Workflows.Migrations;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection.Extensions;

// A registration extension lives in the namespace of the type it extends (ADR-0189).
// ReSharper disable once CheckNamespace
namespace Microsoft.Extensions.DependencyInjection;

/// <summary>DI registration of the workflow store (spec 0083).</summary>
public static class WorkflowsServiceCollectionExtensions {
    /// <summary>
    /// Registers <see cref="IWorkflows"/> on the job store, which it registers too when the host has none, the job of
    /// every composed <see cref="WorkflowDescriptor"/>, the migration stream <c>Elarion.Workflows</c> with the run and
    /// step tables, the sweep of stalled runs the job worker runs, and <c>workflows check</c> on the command line. The package's default registration calls it on a host with a SQL database; an application calls it
    /// only to register the store on a host it composes by hand.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="configuration">
    /// The configuration the job store reads <c>Elarion:Jobs</c> from, when this call registers the store.
    /// </param>
    /// <returns>The service collection.</returns>
    public static IServiceCollection AddElarionWorkflows(this IServiceCollection services,
        IConfiguration? configuration = null) {
        ArgumentNullException.ThrowIfNull(services);
        // A run is a job (spec 0083, FR-002): a host that registered the store itself, with its own options, keeps them.
        if (services.All(static descriptor => descriptor.ServiceType != typeof(IJobs)))
            services.AddElarionJobs(configuration);

        services.AddElarionHandlerSender();
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton(static sp => new WorkflowCatalog(sp.GetServices<WorkflowDescriptor>()));
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IJobDescriptorSource, WorkflowCatalog>(
            static sp => sp.GetRequiredService<WorkflowCatalog>()));
        services.TryAddScoped<IWorkflows, SqlWorkflows>();
        // Spec 0083, FR-042 to FR-044: what the operations on runs read and repair beyond IWorkflows.
        services.TryAddScoped<SqlWorkflows>();
        services.TryAddScoped<WorkflowRunBrowser>();
        services.TryAddScoped<WorkflowRunRepairs>();
        services.TryAddScoped<WorkflowAdvance>();
        // Spec 0083, FR-046: the client event of the starts and ends of steps, off without client events or its topic.
        services.TryAddSingleton<WorkflowChangeFeed>();
        services.TryAddScoped<WorkflowsCommitted>();
        // Spec 0083, FR-048: the ends of the runs, which the host's job store tells as the ends of its jobs.
        services.TryAddSingleton<IJobEndCount, WorkflowRunEnds>();
        // Spec 0083, FR-032: the build a stalled run records, and the worker's sweep that makes the stalled runs due which
        // this build has not replayed yet.
        services.TryAddSingleton(static sp => WorkflowBuild.Of(sp));
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IJobStoreUpkeep, WorkflowStallSweep>());
        // workflows check on the application's command line (FR-033, FR-034).
        if (!services.Any(static d => d.ServiceType == typeof(IElarionCommand)
                                      && ReferenceEquals(d.ImplementationInstance, WorkflowCommands.Instance)))
            services.AddSingleton<IElarionCommand>(WorkflowCommands.Instance);

        StoreDatabase.AddStream(services, WorkflowsMigrations.Stream);
        if (services.All(static d => d.ServiceType != typeof(WorkflowsMigrationMarker))) {
            services.AddSingleton<WorkflowsMigrationMarker>();
            services.AddCodeMigration<WorkflowTablesMigration>();
            services.AddCodeMigration<WorkflowSignalsMigration>();
            services.AddCodeMigration<WorkflowUndoMigration>();
            services.AddCodeMigration<WorkflowStallMigration>();
            services.AddCodeMigration<WorkflowStallPositionMigration>();
        }

        return services;
    }

    // Registers the migration steps once, however often AddElarionWorkflows is called.
    private sealed class WorkflowsMigrationMarker;
}
