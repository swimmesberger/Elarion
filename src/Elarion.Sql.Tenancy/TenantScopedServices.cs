using Elarion.Abstractions.MultiTenancy;
using Microsoft.Extensions.DependencyInjection;

namespace Elarion.Sql.Tenancy;

/// <summary>
/// The application's services, with scopes inside one tenant (ADR-0160): what the migration plan of a tenant's store
/// takes its step scopes from, so that a code step's <c>ISqlSession</c> is that store's, and what the loop across tenants
/// hands its work. With a location, the scope maintains the store whatever its state (provisioning, migration);
/// without one, it is an ordinary scope of an active tenant, refused like any other.
/// </summary>
internal sealed class TenantScopedServices(IServiceProvider root, string tenantId, string? maintainedLocation)
    : IServiceProvider, IServiceScopeFactory {
    /// <inheritdoc />
    public object? GetService(Type serviceType) {
        return serviceType == typeof(IServiceScopeFactory) ? this : root.GetService(serviceType);
    }

    /// <inheritdoc />
    public IServiceScope CreateScope() {
        var scope = root.CreateAsyncScope();
        try {
            if (maintainedLocation is not null)
                scope.ServiceProvider.GetRequiredService<TenantStoreAccess>().Enter(tenantId, maintainedLocation);
            var entered = scope.ServiceProvider.GetRequiredService<ITenantContext>().Scope(tenantId);
            return new TenantScope(scope, entered);
        }
        catch {
            scope.Dispose();
            throw;
        }
    }

    /// <summary>Enters <paramref name="tenantId"/> in a new scope of <paramref name="root"/>.</summary>
    public static AsyncServiceScope CreateScope(IServiceProvider root, string tenantId, string? maintainedLocation = null) {
        return new AsyncServiceScope(new TenantScopedServices(root, tenantId, maintainedLocation).CreateScope());
    }

    private sealed class TenantScope(AsyncServiceScope scope, IDisposable entered) : IServiceScope, IAsyncDisposable {
        public IServiceProvider ServiceProvider => scope.ServiceProvider;

        public void Dispose() {
            entered.Dispose();
            scope.Dispose();
        }

        public ValueTask DisposeAsync() {
            entered.Dispose();
            return scope.DisposeAsync();
        }
    }
}
