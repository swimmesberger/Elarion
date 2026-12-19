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
    /// every composed <see cref="WorkflowDescriptor"/>, and the migration stream <c>Elarion.Workflows</c> with the run and
    /// step tables. The package's default registration calls it on a host with a SQL database; an application calls it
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
        services.TryAddScoped<WorkflowAdvance>();

        StoreDatabase.AddStream(services, WorkflowsMigrations.Stream);
        if (services.All(static d => d.ServiceType != typeof(WorkflowsMigrationMarker))) {
            services.AddSingleton<WorkflowsMigrationMarker>();
            services.AddCodeMigration<WorkflowTablesMigration>();
            services.AddCodeMigration<WorkflowSignalsMigration>();
            services.AddCodeMigration<WorkflowUndoMigration>();
        }

        return services;
    }

    // Registers the migration steps once, however often AddElarionWorkflows is called.
    private sealed class WorkflowsMigrationMarker;
}
