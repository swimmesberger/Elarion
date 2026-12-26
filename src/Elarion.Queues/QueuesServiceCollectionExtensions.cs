using Elarion.Abstractions.MultiTenancy;
using Elarion.Abstractions.Queues;
using Elarion.Migrations;
using Elarion.Queues;
using Elarion.Queues.Migrations;
using Elarion.Queues.Migrations.Catalog;
using Elarion.Sql.Stores;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

// A registration extension lives in the namespace of the type it extends (ADR-0189).
// ReSharper disable once CheckNamespace
namespace Microsoft.Extensions.DependencyInjection;

/// <summary>DI registration for the queues (ADR-0275).</summary>
public static class QueuesServiceCollectionExtensions {
    /// <summary>
    /// Registers <see cref="IQueue{T}"/>, <see cref="IQueueStore"/>, <see cref="IQueueControl"/>, the queue's tables as a
    /// migration stream and, unless <see cref="QueuesOptions.RunWorker"/> is off, the worker that runs the messages.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="configuration">
    /// The host's configuration; its section <see cref="QueuesOptions.SectionName"/> wins over <paramref name="configure"/> and
    /// is read again when it changes.
    /// </param>
    /// <param name="configure">The options from code.</param>
    /// <remarks>A host that keeps a store per tenant adds the stores first.</remarks>
    public static IServiceCollection AddElarionQueues(this IServiceCollection services, IConfiguration? configuration = null,
        Action<QueuesOptions>? configure = null) {
        ArgumentNullException.ThrowIfNull(services);
        var section = configuration?.GetSection(QueuesOptions.SectionName);
        var options = services.AddOptions<QueuesOptions>();
        if (configure is not null) options.Configure(configure);
        if (section is not null) {
            options.Configure(o => o.ReadFrom(section));
            services.AddSingleton<IOptionsChangeTokenSource<QueuesOptions>>(new QueuesOptionsChangeTokenSource(section));
        }

        if (services.Any(static d => d.ServiceType == typeof(QueueCatalog))) return services;

        services.AddElarionJson();
        services.AddElarionMessageContext();
        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton<QueueCatalog>();
        services.AddSingleton<QueueDatabase>();
        services.AddSingleton<QueueWakeUp>();
        services.AddSingleton<QueueHints>();
        services.AddScoped<QueueCommitted>();
        services.AddScoped<SqlQueueStore>();
        services.AddScoped<IQueueStore>(static sp => sp.GetRequiredService<SqlQueueStore>());
        services.AddScoped<IQueueControl, SqlQueueControl>();
        services.AddScoped(typeof(IQueue<>), typeof(SqlQueue<>));
        services.AddSingleton<IQueueTestSupport, QueueTestSupport>();
        StoreDatabase.AddStream(services, QueuesMigrations.Stream);
        services.AddCodeMigration<QueueTablesMigration>();
        if (services.Any(static d => d.ServiceType == typeof(IStoreLoop))) {
            services.AddSingleton<QueuesOwnStoreTables>();
            StoreDatabase.AddStream(services, QueuesCatalogMigrations.Stream);
            services.AddCodeMigration<QueueCatalogTablesMigration>();
        }

        // Read once: whether this node runs messages is decided when the host starts.
        var initial = new QueuesOptions();
        configure?.Invoke(initial);
        if (section is not null) initial.ReadFrom(section);
        if (initial.RunWorker) {
            services.AddSingleton<QueueWorker>();
            services.AddHostedService(static sp => sp.GetRequiredService<QueueWorker>());
        }

        return services;
    }
}
