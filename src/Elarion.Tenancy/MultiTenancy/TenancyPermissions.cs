using Elarion.Abstractions.Authorization;
using Elarion.Abstractions.Identity;

namespace Elarion.Abstractions.MultiTenancy;

/// <summary>The permission of the people who run the whole application, and what counts as holding it (ADR-0327).</summary>
public static class TenancyPermissions {
    /// <summary>
    /// Work for the whole application: in the application's own store, and in any tenant that the request names. It goes beside the
    /// permissions of the operations and allows none by itself.
    /// </summary>
    /// <remarks>
    /// <para>
    /// It is held by name only: a role that is granted it (<c>grants.Grant("operator", TenancyPermissions.WholeApplication)</c>), or a
    /// permission claim. <c>GrantAll</c> and <c>GrantAllToAuthenticated</c> do not include it, because the administrators of a tenant
    /// usually hold everything, and one whose sign-in lost its tenant must not become an operator of all of them. For the same reason it
    /// is in no permission set and not in the permission catalog.
    /// </para>
    /// <para>A caller whose principal names a tenant never holds it, whatever roles that tenant gives them.</para>
    /// </remarks>
    public const string WholeApplication = "tenants.wholeApplication";

    /// <summary>
    /// The claim of an anonymous request that names its tenant, on an identity that is not authenticated: the calls it starts in scopes of
    /// their own are then in that tenant too.
    /// </summary>
    public const string RequestTenantClaim = "elarion:request-tenant";

    /// <summary>Whether <paramref name="user"/> works for the whole application.</summary>
    /// <param name="user">The caller.</param>
    /// <param name="tenantClaim">The claim that names a caller's tenant (<c>StoreClaim.Type</c>).</param>
    /// <param name="options">The host's grants, or <see langword="null"/> in a host without authorization.</param>
    /// <param name="grants">The same grants with their sets expanded, or <see langword="null"/>.</param>
    public static bool WorksForWholeApplication(
        ICurrentUser user, string tenantClaim, AuthorizationOptions? options, IPermissionGrants? grants) {
        ArgumentNullException.ThrowIfNull(user);
        ArgumentNullException.ThrowIfNull(tenantClaim);
        if (!user.IsAuthenticated || user.GetClaimValues(tenantClaim).Any()) return false;
        if (!PermissionCeiling.Admits(user, grants, WholeApplication)) return false;
        if (user.HasClaim(grants?.PermissionClaimType ?? AuthorizationOptions.DefaultPermissionClaimType, WholeApplication))
            return true;

        return options is not null && options.RoleGrants.Any(grant => grant.Value.Contains(WholeApplication) && user.IsInRole(grant.Key));
    }
}
