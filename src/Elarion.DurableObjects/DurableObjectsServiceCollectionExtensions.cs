using Elarion.Abstractions.DurableObjects;
using Elarion.Abstractions.Queues;
using Elarion.DurableObjects;
using Elarion.DurableObjects.Migrations;
using Elarion.Sql.Stores;
using Microsoft.Extensions.DependencyInjection.Extensions;

// A registration extension lives in the namespace of the type it extends (ADR-0189).
// ReSharper disable once CheckNamespace
namespace Microsoft.Extensions.DependencyInjection;

/// <summary>Registers the durable object runtime on the SQL session (spec 0074, ADR-0231).</summary>
public static class DurableObjectsServiceCollectionExtensions {
    /// <summary>
    /// Registers <see cref="IDurableObjects"/> on the scope's SQL session, the consumers of the objects' alarms, and the
    /// migration stream that creates <c>elarion_durable_objects</c>. A host on PostgreSQL that references
    /// <c>Elarion.DurableObjects</c> gets this from the composition entry as soon as something uses durable objects.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <returns>The same service collection for chaining.</returns>
    /// <remarks>
    /// The objects are the <see cref="DurableObjectDescriptor"/> singletons the build registers with each module. An alarm
    /// is a message (spec 0074, FR-026), so this registers the queues too. An <see cref="IDurableObjects"/> of its own that
    /// the host registered before stays, and this adds nothing beside it. The store keeps its table on PostgreSQL only (FR-028); its migration refuses another database by name.
    /// </remarks>
    public static IServiceCollection AddElarionDurableObjects(this IServiceCollection services) {
        ArgumentNullException.ThrowIfNull(services);
        if (services.Any(static d => d.ServiceType == typeof(IDurableObjects)) && services.All(static d => d.ServiceType != typeof(DurableObjectRuntime)))
            return services;

        services.AddElarionQueues();
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton(static sp => new DurableObjectCatalog(sp.GetServices<DurableObjectDescriptor>()));
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IQueueHandlerSource, DurableObjectCatalog>(
            static sp => sp.GetRequiredService<DurableObjectCatalog>()));
        services.TryAddSingleton<DurableObjectGate>();
        services.TryAddScoped<DurableObjectRuntime>();
        services.TryAddScoped<IDurableObjects>(static sp => sp.GetRequiredService<DurableObjectRuntime>());
        services.TryAddScoped<IDurableObjectCalls>(static sp => sp.GetRequiredService<DurableObjectRuntime>());

        StoreDatabase.AddStream(services, DurableObjectsMigrations.Stream);
        if (services.All(static d => d.ServiceType != typeof(DurableObjectsMigrationMarker))) {
            services.AddSingleton<DurableObjectsMigrationMarker>();
            services.AddCodeMigration<DurableObjectsTableMigration>();
            services.AddCodeMigration<DurableObjectsWithoutTenantMigration>();
        }

        return services;
    }

    // Registers the migration step once, however often AddElarionDurableObjects is called.
    private sealed class DurableObjectsMigrationMarker;
}
