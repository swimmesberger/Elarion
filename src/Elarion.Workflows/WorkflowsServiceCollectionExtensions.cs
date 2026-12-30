using Elarion.Abstractions.Hosting;
using Elarion.Abstractions.Workflows;
using Elarion.Abstractions.Jobs;
using Elarion.Abstractions.Queues;
using Elarion.ConfigurationSections;
using Elarion.Jobs;
using Elarion.Sql.Stores;
using Elarion.Workflows;
using Elarion.Workflows.Migrations;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;

// A registration extension lives in the namespace of the type it extends (ADR-0189).
// ReSharper disable once CheckNamespace
namespace Microsoft.Extensions.DependencyInjection;

/// <summary>DI registration of the workflow store (spec 0083).</summary>
public static class WorkflowsServiceCollectionExtensions {
    /// <summary>
    /// Registers <see cref="IWorkflows"/>, the consumer of every composed <see cref="WorkflowDescriptor"/> on the queue, the
    /// migration stream <c>Elarion.Workflows</c> with the tables of the runs, the purge of ended runs and the sweep of stalled
    /// ones on a node that runs messages, and <c>workflows check</c> on the command line; the queues and the job store too.
    /// The package's default registration calls it on a host with a SQL database as soon as something uses workflows; an
    /// application calls it only to set options from code, or on a host it composes by hand.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="configure">
    /// The options from code; the section <see cref="WorkflowsOptions.SectionName"/> of the host's configuration wins over them.
    /// </param>
    /// <returns>The service collection.</returns>
    /// <remarks>
    /// Safe to call twice: each call adds its options. An <see cref="IWorkflows"/> of its own that the host registered before
    /// stays, and this adds nothing beside it.
    /// </remarks>
    public static IServiceCollection AddElarionWorkflows(this IServiceCollection services, Action<WorkflowsOptions>? configure = null) {
        ArgumentNullException.ThrowIfNull(services);
        SectionOptions.Add<WorkflowsOptions>(services, WorkflowsOptions.SectionName, static (options, section) => options.ReadFrom(section), configure);
        if (services.Any(static d => d.ServiceType == typeof(IWorkflows)) && services.All(static d => d.ServiceType != typeof(SqlWorkflows)))
            return services;

        // A run goes on by messages, and its steps can run as jobs (spec 0083, FR-002, FR-012).
        services.AddElarionQueues();
        services.AddElarionJobs();

        services.AddElarionHandlerSender();
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton(static sp => new WorkflowCatalog(sp.GetServices<WorkflowDescriptor>()));
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IJobDescriptorSource, WorkflowCatalog>(
            static sp => sp.GetRequiredService<WorkflowCatalog>()));
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IQueueHandlerSource, WorkflowCatalog>(
            static sp => sp.GetRequiredService<WorkflowCatalog>()));
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IJobParentObserver, WorkflowStepJobs>());
        services.TryAddScoped<WorkflowRunStore>();
        services.TryAddScoped<IWorkflows, SqlWorkflows>();
        // Spec 0083, FR-042 to FR-044: what the operations on runs read and repair beyond IWorkflows.
        services.TryAddScoped<SqlWorkflows>();
        services.TryAddScoped<WorkflowRunBrowser>();
        services.TryAddScoped<WorkflowRunRepairs>();
        services.TryAddScoped<WorkflowAdvance>();
        // Spec 0083, FR-046: the client event of the starts and ends of steps, off without client events or its topic.
        services.TryAddSingleton<WorkflowChangeFeed>();
        services.TryAddScoped<WorkflowsCommitted>();
        // Spec 0083, FR-032: the build a stalled run records, and the upkeep that makes the stalled runs due which this build
        // has not replayed yet, and deletes the ended ones past their retention.
        services.TryAddSingleton(static sp => WorkflowBuild.Of(sp));
        services.TryAddSingleton<WorkflowUpkeep>();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IHostedService, WorkflowUpkeep>(
            static sp => sp.GetRequiredService<WorkflowUpkeep>()));
        // workflows check on the application's command line (FR-033, FR-034).
        if (!services.Any(static d => d.ServiceType == typeof(IElarionCommand)
                                      && ReferenceEquals(d.ImplementationInstance, WorkflowCommands.Instance)))
            services.AddSingleton<IElarionCommand>(WorkflowCommands.Instance);

        StoreDatabase.AddStream(services, WorkflowsMigrations.Stream);
        if (services.All(static d => d.ServiceType != typeof(WorkflowsMigrationMarker))) {
            services.AddSingleton<WorkflowsMigrationMarker>();
            services.AddCodeMigration<WorkflowTablesMigration>();
            services.AddCodeMigration<WorkflowsWithoutTenantMigration>();
        }

        return services;
    }

    // Registers the migration steps once, however often AddElarionWorkflows is called.
    private sealed class WorkflowsMigrationMarker;
}
