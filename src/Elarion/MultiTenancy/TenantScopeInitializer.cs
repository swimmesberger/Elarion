using System.Security.Claims;
using Elarion.Abstractions.Dispatch;
using Elarion.Abstractions.MultiTenancy;
using Microsoft.Extensions.DependencyInjection;

namespace Elarion.MultiTenancy;

/// <summary>
/// Tells the scope's <see cref="TenantContext"/> which principal the dispatch-scope rail seeded, so a tenant resolved
/// for one caller is not kept for another one seeded into the same scope later (<c>SeedElarionCurrentUser</c> after a
/// route group's own authentication, a connection's promoted identity). Registered by <c>AddElarionTenantScoping</c>
/// beside the current-user initializer; stateless singleton.
/// </summary>
internal sealed class TenantScopeInitializer : IDispatchScopeInitializer {
    /// <inheritdoc />
    public void Initialize(IServiceProvider callScope, DispatchScopeContext context) {
        // A host that replaced ITenantContext keeps its own caching rules.
        if (callScope.GetService<ITenantContext>() is not TenantContext tenant) return;

        context.TryGet<ClaimsPrincipal>(out var principal);
        tenant.PrincipalSeeded(principal);
    }
}
