using Elarion.Abstractions.MultiTenancy;
using Elarion.Abstractions.Queues;
using Elarion.Migrations;
using Elarion.Queues;
using Elarion.Queues.Migrations;
using Elarion.Queues.Migrations.Catalog;
using Elarion.Sql.Stores;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

// A registration extension lives in the namespace of the type it extends (ADR-0189).
// ReSharper disable once CheckNamespace
namespace Microsoft.Extensions.DependencyInjection;

/// <summary>DI registration for the queues (ADR-0275).</summary>
public static class QueuesServiceCollectionExtensions {
    /// <summary>
    /// Registers <see cref="IQueue{T}"/>, <see cref="IOutsideConsumer{T}"/>, <see cref="IQueueStore"/>, <see cref="IQueueControl"/>, the queue's tables as a
    /// migration stream and, unless <see cref="QueuesOptions.RunWorker"/> is off, the worker that runs the messages.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="configuration">
    /// The host's configuration; its section <see cref="QueuesOptions.SectionName"/> wins over <paramref name="configure"/> and
    /// is read again when it changes.
    /// </param>
    /// <param name="configure">The options from code.</param>
    /// <remarks>
    /// A host that keeps a store per tenant adds the stores before its own call. A second call, by the host or by a package whose messages the
    /// queue keeps, adds its options to those of the first.
    /// </remarks>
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

        // A layer may have added the queues before the host did, without options: every call counts, whichever comes first.
        var registration = services.Select(static d => d.ImplementationInstance).OfType<QueuesRegistration>().FirstOrDefault();
        var isFirst = registration is null;
        registration ??= new QueuesRegistration();
        configure?.Invoke(registration.Options);
        if (section is not null) registration.Options.ReadFrom(section);
        registration.AddOrRemoveWorker(services);
        if (isFirst) AddOnce(services, registration);
        // The stores may have been added since the first call.
        if (services.Any(static d => d.ServiceType == typeof(IStoreLoop)) && services.All(static d => d.ServiceType != typeof(QueuesOwnStoreTables))) {
            services.AddSingleton<QueuesOwnStoreTables>();
            StoreDatabase.AddStream(services, QueuesCatalogMigrations.Stream);
            services.AddCodeMigration<QueueCatalogTablesMigration>();
            services.AddCodeMigration<QueueCatalogExpiryMigration>();
            services.AddCodeMigration<QueueCatalogUnreadableMigration>();
            services.AddCodeMigration<QueueCatalogKeysMigration>();
        }

        return services;
    }

    private static void AddOnce(IServiceCollection services, QueuesRegistration registration) {
        services.AddSingleton(registration);

        services.AddElarionJson();
        services.AddElarionMessageContext();
        services.AddElarionNodeHints();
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
        services.AddScoped(typeof(IOutsideConsumer<>), typeof(SqlOutsideConsumer<>));
        services.AddSingleton<IQueueTestSupport, QueueTestSupport>();
        StoreDatabase.AddStream(services, QueuesMigrations.Stream);
        services.AddCodeMigration<QueueTablesMigration>();
        services.AddCodeMigration<QueueExpiryMigration>();
        services.AddCodeMigration<QueueUnreadableMigration>();
        services.AddCodeMigration<QueueKeysMigration>();
    }

    /// <summary>What the calls so far said. Whether this node runs messages is decided by them, not by a later change.</summary>
    private sealed class QueuesRegistration {
        private readonly ServiceDescriptor[] _worker = [
            ServiceDescriptor.Singleton<QueueWorker, QueueWorker>(),
            ServiceDescriptor.Singleton<IHostedService>(static sp => sp.GetRequiredService<QueueWorker>())
        ];

        public QueuesOptions Options { get; } = new();

        public void AddOrRemoveWorker(IServiceCollection services) {
            foreach (var descriptor in _worker) {
                var has = services.Contains(descriptor);
                if (Options.RunWorker && !has) services.Add(descriptor);
                else if (!Options.RunWorker && has) services.Remove(descriptor);
            }
        }
    }
}
