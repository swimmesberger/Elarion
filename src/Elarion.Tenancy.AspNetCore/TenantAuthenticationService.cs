using System.Security.Claims;
using Elarion.Abstractions.Authorization;
using Elarion.Abstractions.MultiTenancy;
using Elarion.Abstractions.Stores;
using Elarion.Identity;
using Elarion.MultiTenancy;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Elarion.Tenancy.AspNetCore;

/// <summary>
/// Binds a sign-in to the tenant it was made in (ADR-0327). The accounts are in the tenants' stores, so the same user id can be two people:
/// the cookie of one tenant must be worth nothing in another one.
/// </summary>
internal sealed class TenantAuthenticationService(IAuthenticationService inner, StoreClaim tenantClaim, ChosenTenant chosen) : IAuthenticationService {
    // In the ticket's properties and not only in the principal: ASP.NET Core Identity makes the principal of a cookie anew every half hour.
    internal const string TenantItem = "elarion.tenant";

    /// <inheritdoc />
    public async Task<AuthenticateResult> AuthenticateAsync(HttpContext context, string? scheme) {
        // Before the handler runs: it reads the accounts, which are in the tenant's store.
        var named = RequestTenant.Of(context);
        var result = await inner.AuthenticateAsync(context, scheme).ConfigureAwait(false);
        if (!result.Succeeded) return result;

        var principal = result.Principal;
        if (result.Properties.Items.TryGetValue(TenantItem, out var bound) && bound is not null
            && !principal.HasClaim(claim => claim.Type == tenantClaim.Type))
            principal = With(principal, bound);

        if (named.Id is null) return With(result, principal);
        if (named.Entered is not { } tenant) return AuthenticateResult.NoResult();

        var tenants = principal.FindAll(tenantClaim.Type).Select(static claim => claim.Value).ToList();
        if (tenants is [var own])
            return string.Equals(own, tenant, StringComparison.Ordinal) ? With(result, principal) : AuthenticateResult.NoResult();

        // Whoever works for the whole application picks the tenant with the request.
        return tenants.Count == 0 && WorksForWholeApplication(context, principal)
            ? With(result, With(principal, tenant, chosen.CreateClaim()))
            : AuthenticateResult.NoResult();
    }

    /// <inheritdoc />
    public Task SignInAsync(HttpContext context, string? scheme, ClaimsPrincipal principal, AuthenticationProperties? properties) {
        ArgumentNullException.ThrowIfNull(principal);
        if (RequestTenant.Of(context).Entered is not { } tenant)
            return inner.SignInAsync(context, scheme, principal, properties);

        properties ??= new AuthenticationProperties();
        properties.Items[TenantItem] = tenant;
        return inner.SignInAsync(context, scheme, principal, properties);
    }

    /// <inheritdoc />
    public Task ChallengeAsync(HttpContext context, string? scheme, AuthenticationProperties? properties) {
        return inner.ChallengeAsync(context, scheme, properties);
    }

    /// <inheritdoc />
    public Task ForbidAsync(HttpContext context, string? scheme, AuthenticationProperties? properties) {
        return inner.ForbidAsync(context, scheme, properties);
    }

    /// <inheritdoc />
    public Task SignOutAsync(HttpContext context, string? scheme, AuthenticationProperties? properties) {
        return inner.SignOutAsync(context, scheme, properties);
    }

    private bool WorksForWholeApplication(HttpContext context, ClaimsPrincipal principal) {
        var services = context.RequestServices;
        if (services.GetService<ClaimsCurrentUserOptions>() is not { } options) return false;

        var grants = services.GetService<IPermissionGrants>();
        return TenancyPermissions.WorksForWholeApplication(ClaimsPrincipalCurrentUser.Of(principal, options, grants), tenantClaim.Type,
            services.GetService<AuthorizationOptions>(), grants);
    }

    private ClaimsPrincipal With(ClaimsPrincipal principal, string tenant, params ReadOnlySpan<Claim> more) {
        var added = principal.Clone();
        added.AddIdentity(new ClaimsIdentity([new Claim(tenantClaim.Type, tenant), .. more]));
        return added;
    }

    private static AuthenticateResult With(AuthenticateResult result, ClaimsPrincipal principal) {
        return ReferenceEquals(result.Principal, principal)
            ? result
            : AuthenticateResult.Success(new AuthenticationTicket(principal, result.Properties, result.Ticket!.AuthenticationScheme));
    }
}
