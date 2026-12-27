using Elarion.Abstractions.MultiTenancy;
using Elarion.AmbientTenant;
using Elarion.Sql;
using Microsoft.Extensions.DependencyInjection;

namespace Elarion.Queues;

/// <summary>Present when the tables of the application's own store were registered.</summary>
internal sealed class QueuesOwnStoreTables;

/// <summary>
/// The store one call works on. On one database, and in a tenant, it is the scope's. Where the host keeps a store per
/// tenant, a call in no tenant works on the application's own: in the scope's transaction when one is open, since that is
/// on the own store already, and otherwise in a scope of its own there.
/// </summary>
internal sealed class QueueStoreCall : IAsyncDisposable {
    private readonly AsyncServiceScope? _owned;

    private QueueStoreCall(IServiceProvider services, QueueTables tables, string key, string? tenant, AsyncServiceScope? owned) {
        Services = services;
        Session = services.GetRequiredService<ISqlSession>();
        Tables = tables;
        Key = key;
        Tenant = tenant;
        _owned = owned;
    }

    public IServiceProvider Services { get; }
    public ISqlSession Session { get; }
    public QueueTables Tables { get; }

    /// <summary>The store as the worker keys it.</summary>
    public string Key { get; }

    /// <summary>The tenant of the caller, whose messages alone it sees, or <see langword="null"/>.</summary>
    public string? Tenant { get; }

    public static QueueStoreCall Open(IServiceProvider services) {
        var tenant = TenantLabel.Read(services);
        if (services.GetService(typeof(IStoreLoop)) is not IStoreLoop loop)
            return new QueueStoreCall(services, QueueTables.Default, "", tenant, null);

        if (tenant is not null) return new QueueStoreCall(services, QueueTables.Default, tenant, tenant, null);

        if (services.GetService(typeof(QueuesOwnStoreTables)) is null)
            throw new InvalidOperationException(
                "The application's own store has no queue tables, because AddElarionQueues was called before the stores were added. Add the "
                + "stores first (UsePostgreSqlTenantStores, UseSqliteTenantStores or AddElarion…TenantStores).");

        if (services.GetRequiredService<ISqlSession>().CurrentTransaction is not null)
            return new QueueStoreCall(services, QueueTables.Own, "", null, null);

        var scope = loop.OwnStore.CreateAsyncScope();
        return new QueueStoreCall(scope.ServiceProvider, QueueTables.Own, "", null, scope);
    }

    public ValueTask DisposeAsync() {
        return _owned?.DisposeAsync() ?? ValueTask.CompletedTask;
    }
}
