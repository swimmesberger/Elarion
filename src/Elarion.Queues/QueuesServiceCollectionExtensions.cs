using Elarion.Abstractions.Queues;
using Elarion.Abstractions.Stores;
using Elarion.ConfigurationSections;
using Elarion.Migrations;
using Elarion.Queues;
using Elarion.Queues.Migrations;
using Elarion.Queues.Migrations.Catalog;
using Elarion.Sql.Stores;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;

// A registration extension lives in the namespace of the type it extends (ADR-0189).
// ReSharper disable once CheckNamespace
namespace Microsoft.Extensions.DependencyInjection;

/// <summary>DI registration for the queues (ADR-0275).</summary>
public static class QueuesServiceCollectionExtensions {
    /// <summary>
    /// Registers <see cref="IQueue{T}"/>, <see cref="IOutsideConsumer{T}"/>, <see cref="IQueueStore"/>, <see cref="IQueueControl"/>, the queue's tables as a
    /// migration stream and the worker that runs the messages, which stays idle where <see cref="QueuesOptions.RunWorker"/> is off.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="configure">
    /// The options from code. The section <see cref="QueuesOptions.SectionName"/> of the host's configuration wins over them and is
    /// read again when it changes.
    /// </param>
    /// <remarks>
    /// Safe to call twice, by the host and by every package whose messages the queue keeps, in any order: each call adds its
    /// options. An <see cref="IQueueStore"/> of its own that the host registered before stays, and this adds nothing beside it.
    /// </remarks>
    public static IServiceCollection AddElarionQueues(this IServiceCollection services, Action<QueuesOptions>? configure = null) {
        ArgumentNullException.ThrowIfNull(services);
        SectionOptions.Add<QueuesOptions>(services, QueuesOptions.SectionName, static (options, section) => options.ReadFrom(section), configure);

        var isRegistered = services.Any(static d => d.ServiceType == typeof(SqlQueueStore));
        if (!isRegistered && services.Any(static d => d.ServiceType == typeof(IQueueStore))) return services;

        if (!isRegistered) AddOnce(services);
        // The stores may have been added since the first call.
        if (services.Any(static d => d.ServiceType == typeof(IStoreLoop)) && services.All(static d => d.ServiceType != typeof(QueuesOwnStoreTables))) {
            services.AddSingleton<QueuesOwnStoreTables>();
            StoreDatabase.AddStream(services, QueuesCatalogMigrations.Stream);
            services.AddCodeMigration<QueueCatalogTablesMigration>();
            services.AddCodeMigration<QueueCatalogExpiryMigration>();
            services.AddCodeMigration<QueueCatalogUnreadableMigration>();
            services.AddCodeMigration<QueueCatalogKeysMigration>();
            services.AddCodeMigration<QueueCatalogWithoutTenantMigration>();
        }

        return services;
    }

    private static void AddOnce(IServiceCollection services) {
        services.AddElarionJson();
        services.AddElarionMessageContext();
        services.AddElarionNodeHints();
        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton<QueueCatalog>();
        services.AddSingleton<QueueDatabase>();
        services.AddSingleton<QueueWakeUp>();
        services.AddSingleton<QueueHints>();
        services.AddScoped<QueueCommitted>();
        services.AddScoped<MessageHold>();
        services.AddScoped<SqlQueueStore>();
        services.AddScoped<IQueueStore>(static sp => sp.GetRequiredService<SqlQueueStore>());
        services.AddScoped<IQueueControl, SqlQueueControl>();
        services.AddScoped(typeof(IQueue<>), typeof(SqlQueue<>));
        services.AddScoped(typeof(IOutsideConsumer<>), typeof(SqlOutsideConsumer<>));
        services.AddSingleton<IQueueTestSupport, QueueTestSupport>();
        StoreDatabase.AddStream(services, QueuesMigrations.Stream);
        services.AddCodeMigration<QueueTablesMigration>();
        services.AddCodeMigration<QueueExpiryMigration>();
        services.AddCodeMigration<QueueUnreadableMigration>();
        services.AddCodeMigration<QueueKeysMigration>();
        services.AddCodeMigration<QueueWithoutTenantMigration>();
        services.AddSingleton<QueueWorker>();
        services.AddSingleton<IHostedService>(static sp => sp.GetRequiredService<QueueWorker>());
    }
}
