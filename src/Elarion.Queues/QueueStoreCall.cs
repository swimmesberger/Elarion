using Elarion.Abstractions.Stores;
using Elarion.Sql;
using Microsoft.Extensions.DependencyInjection;

namespace Elarion.Queues;

/// <summary>Present when the tables of the application's own store were registered.</summary>
internal sealed class QueuesOwnStoreTables;

/// <summary>
/// The store one call works on. On one database it is the scope's, and so it is in a scope that is in one of several stores. A
/// scope that is in none of them works on the application's own: in the scope's transaction when one is open, since that is on
/// the own store already, and otherwise in a scope of its own there.
/// </summary>
internal sealed class QueueStoreCall : IAsyncDisposable {
    private readonly AsyncServiceScope? _owned;

    private QueueStoreCall(IServiceProvider services, QueueTables tables, string key, AsyncServiceScope? owned) {
        Services = services;
        Session = services.GetRequiredService<ISqlSession>();
        Tables = tables;
        Key = key;
        _owned = owned;
    }

    public IServiceProvider Services { get; }
    public ISqlSession Session { get; }
    public QueueTables Tables { get; }

    /// <summary>The store as the worker keys it.</summary>
    public string Key { get; }

    public static QueueStoreCall Open(IServiceProvider services) {
        if (services.GetService(typeof(IStoreLoop)) is not IStoreLoop loop)
            return new QueueStoreCall(services, QueueTables.Default, "", null);

        if (StoreScope.In(services).Key is { } key) return new QueueStoreCall(services, QueueTables.Default, key, null);

        if (services.GetService(typeof(QueuesOwnStoreTables)) is null)
            throw new InvalidOperationException(
                "The application's own store has no queue tables, because AddElarionQueues was called before the stores were added. Add the "
                + "stores first (UseTenantStores or AddElarionTenantStores).");

        if (services.GetRequiredService<ISqlSession>().CurrentTransaction is not null)
            return new QueueStoreCall(services, QueueTables.Own, "", null);

        var scope = loop.OwnStore.CreateAsyncScope();
        return new QueueStoreCall(scope.ServiceProvider, QueueTables.Own, "", scope);
    }

    public ValueTask DisposeAsync() {
        return _owned?.DisposeAsync() ?? ValueTask.CompletedTask;
    }
}
