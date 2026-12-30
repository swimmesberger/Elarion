using System.Security.Claims;
using Elarion.Abstractions.Authorization;

namespace Elarion.AppPasswords.AspNetCore;

/// <summary>The claims both schemes add to every principal.</summary>
internal static class AppPasswordPrincipals {
    /// <summary>
    /// Adds the app password's id, scope, kind of owner and holder, if it has one, and one <see cref="PermissionCeiling.ClaimType"/> claim per
    /// name of <paramref name="ceiling"/> (spec 0081, FR-012), to an authenticated identity of <paramref name="principal"/>.
    /// An identity the application left unauthenticated would sign nobody in, so the scheme authenticates a copy of it under
    /// its own name.
    /// </summary>
    public static ClaimsPrincipal WithClaims(ClaimsPrincipal principal, AppPasswordMatch match,
        IReadOnlyList<string> ceiling, string schemeName, string issuer) {
        if (principal.Identity is not ClaimsIdentity { IsAuthenticated: true } identity) {
            var source = principal.Identity as ClaimsIdentity;
            identity = new ClaimsIdentity(
                source?.Claims ?? [], schemeName,
                source?.NameClaimType ?? ClaimsIdentity.DefaultNameClaimType,
                source?.RoleClaimType ?? ClaimsIdentity.DefaultRoleClaimType);
            principal = new ClaimsPrincipal(identity);
        }

        Add(AppPasswordClaimTypes.Id, match.Id);
        Add(AppPasswordClaimTypes.Scope, match.Scope.Value);
        var kind = match.PrincipalKind == AppPasswordPrincipalKind.ServiceAccount
            ? AppPasswordClaimTypes.ServiceAccountKind
            : AppPasswordClaimTypes.UserKind;
        // IServiceAccountPrincipals has said it already, for a principal it made.
        if (!principal.HasClaim(AppPasswordClaimTypes.PrincipalKind, kind)) Add(AppPasswordClaimTypes.PrincipalKind, kind);
        // Whom the store judges while a connection or a stream is open (spec 0141, FR-012), and what an account can lose.
        if (match.IsStored) {
            Add(AppPasswordClaimTypes.Stored, "true");
            if (match.ServiceAccount is { Roles.Count: > 0 } withRoles)
                Add(AppPasswordClaimTypes.ServiceAccountRoles, string.Join('\n', withRoles.Roles));
            if (match.ServiceAccount is { Permissions.Count: > 0 } withPermissions)
                Add(AppPasswordClaimTypes.ServiceAccountPermissions, string.Join('\n', withPermissions.Permissions));
        }

        if (match.Holder is { } holder) {
            Add(AppPasswordClaimTypes.HolderKind, holder.Kind);
            Add(AppPasswordClaimTypes.HolderId, holder.Id);
        }

        foreach (var name in ceiling) Add(PermissionCeiling.ClaimType, name);
        return principal;

        void Add(string type, string value) {
            identity.AddClaim(new Claim(type, value, ClaimValueTypes.String, issuer));
        }
    }
}
