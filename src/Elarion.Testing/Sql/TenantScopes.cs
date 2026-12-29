using Elarion.Abstractions.MultiTenancy;
using Microsoft.Extensions.DependencyInjection;

namespace Elarion.Testing.Sql;

/// <summary>The scopes of one tenant's store, as a worker gets them from the loop across stores.</summary>
internal sealed class TenantScopes(IServiceProvider root, string tenantId) : IServiceScopeFactory {
    public IServiceScope CreateScope() {
        var scope = root.CreateAsyncScope();
        try {
            var entered = scope.ServiceProvider.GetRequiredService<ITenantContext>().Scope(tenantId);
            return new TenantScope(scope, entered);
        }
        catch {
            scope.Dispose();
            throw;
        }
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
