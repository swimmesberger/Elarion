using System.Security.Claims;
using Elarion.Abstractions.MultiTenancy;
using Elarion.Sql.Tenancy;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Elarion.Tenancy.AspNetCore;

/// <summary>
/// The tenant a request named, found once per request: by the middleware, or by the authentication where that runs first, as it does in a
/// <c>WebApplication</c> that does not place it itself.
/// </summary>
internal sealed class RequestTenant : IDisposable {
    private IDisposable? _entered;

    /// <summary>The tenant's id as the request gives it, or <see langword="null"/> when it names none.</summary>
    public string? Id { get; private init; }

    /// <summary>Whether this node serves it.</summary>
    public TenantService Service { get; private init; }

    /// <summary>The tenant the request works in, or <see langword="null"/>.</summary>
    public string? Entered => Service == TenantService.Served ? Id : null;

    public static RequestTenant Of(HttpContext context) {
        if (context.Features.Get<RequestTenant>() is { } known) return known;

        var services = context.RequestServices;
        var id = services.GetRequiredService<TenantRequestReader>()(context);
        var tenant = new RequestTenant {
            Id = id,
            // An id that cannot be one is not looked up: the lookup reads the catalog for a name it does not know.
            Service = TenantIds.IsValid(id) ? services.GetRequiredService<ITenantDirectory>().Find(id!) : TenantService.Unknown
        };
        context.Features.Set(tenant);
        if (tenant.Entered is not { } entered) return tenant;

        tenant._entered = services.GetRequiredService<ITenantContext>().Scope(entered);
        context.Response.RegisterForDispose(tenant);
        // What the request starts in scopes of their own, such as a tool call over MCP, knows the tenant from the principal.
        if (context.User.Identity?.IsAuthenticated != true)
            context.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(TenancyPermissions.RequestTenantClaim, entered)]));
        return tenant;
    }

    public void Dispose() {
        _entered?.Dispose();
    }
}
