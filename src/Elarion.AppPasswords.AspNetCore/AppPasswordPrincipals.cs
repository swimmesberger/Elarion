using System.Security.Claims;
using Elarion.Abstractions.Authorization;

namespace Elarion.AppPasswords.AspNetCore;

/// <summary>The claims both schemes add to the principal the application created.</summary>
internal static class AppPasswordPrincipals {
    /// <summary>
    /// Adds the app password's id and scope, and for an API token one <see cref="PermissionCeiling.ClaimType"/> claim per
    /// name in its scope (spec 0081, FR-012), to an authenticated identity of <paramref name="principal"/>. An identity
    /// the application left unauthenticated would sign nobody in, so the scheme authenticates a copy of it under its
    /// own name.
    /// </summary>
    public static ClaimsPrincipal WithClaims(ClaimsPrincipal principal, AppPasswordMatch match, string schemeName,
        string issuer) {
        if (principal.Identity is not ClaimsIdentity { IsAuthenticated: true } identity) {
            var source = principal.Identity as ClaimsIdentity;
            identity = new ClaimsIdentity(
                source?.Claims ?? [], schemeName,
                source?.NameClaimType ?? ClaimsIdentity.DefaultNameClaimType,
                source?.RoleClaimType ?? ClaimsIdentity.DefaultRoleClaimType);
            principal = new ClaimsPrincipal(identity);
        }

        identity.AddClaim(new Claim(AppPasswordClaimTypes.Id, match.Id, ClaimValueTypes.String, issuer));
        identity.AddClaim(new Claim(AppPasswordClaimTypes.Scope, match.Scope.Value, ClaimValueTypes.String, issuer));
        if (match.Scope.Kind == AppPasswordScopeKind.Api)
            foreach (var permission in match.Scope.Permissions)
                identity.AddClaim(new Claim(PermissionCeiling.ClaimType, permission, ClaimValueTypes.String, issuer));
        return principal;
    }
}
