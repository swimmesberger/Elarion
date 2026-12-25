using Elarion.Abstractions.Queues;
using Elarion.Migrations;
using Elarion.Queues;
using Elarion.Queues.Migrations;
using Elarion.Sql.Stores;
using Microsoft.Extensions.DependencyInjection.Extensions;

// A registration extension lives in the namespace of the type it extends (ADR-0189).
// ReSharper disable once CheckNamespace
namespace Microsoft.Extensions.DependencyInjection;

/// <summary>DI registration for the queues (ADR-0268).</summary>
public static class QueuesServiceCollectionExtensions {
    /// <summary>
    /// Registers <see cref="IQueue{T}"/>, <see cref="IQueueStore"/>, the queue's tables as a migration stream and, unless
    /// <see cref="QueuesOptions.RunWorker"/> is off, the worker that runs the messages.
    /// </summary>
    public static IServiceCollection AddElarionQueues(this IServiceCollection services, Action<QueuesOptions>? configure = null) {
        ArgumentNullException.ThrowIfNull(services);
        if (services.Any(static d => d.ServiceType == typeof(QueueCatalog))) return services;

        var options = new QueuesOptions();
        configure?.Invoke(options);
        services.AddSingleton(options);
        services.AddElarionJson();
        services.AddElarionMessageContext();
        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton<QueueCatalog>();
        services.AddScoped<SqlQueueStore>();
        services.AddScoped<IQueueStore>(static sp => sp.GetRequiredService<SqlQueueStore>());
        services.AddScoped(typeof(IQueue<>), typeof(SqlQueue<>));
        StoreDatabase.AddStream(services, QueuesMigrations.Stream);
        services.AddCodeMigration<QueueTablesMigration>();
        if (options.RunWorker) {
            services.AddSingleton<QueueWorker>();
            services.AddHostedService(static sp => sp.GetRequiredService<QueueWorker>());
        }

        return services;
    }
}
