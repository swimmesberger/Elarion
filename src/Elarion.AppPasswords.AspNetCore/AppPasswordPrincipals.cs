using System.Security.Claims;
using Elarion.Abstractions.Authorization;
using Elarion.Identity;
using Microsoft.Extensions.DependencyInjection;

namespace Elarion.AppPasswords.AspNetCore;

/// <summary>The principal of a service account, and the claims both schemes add to every principal.</summary>
internal static class AppPasswordPrincipals {
    /// <summary>
    /// The principal of the enabled service account the match names: its id, its name and its roles, under the claim types
    /// the host's current user reads. Null when the verifier returned no account, or a disabled one.
    /// </summary>
    public static ClaimsPrincipal? OfServiceAccount(AppPasswordPrincipalContext context) {
        if (context.Match.ServiceAccount is not { DisabledAt: null } account) return null;
        var types = context.Services.GetService<ClaimsCurrentUserOptions>() ?? new ClaimsCurrentUserOptions();
        var identity = new ClaimsIdentity(context.Scheme.Name, ClaimTypes.Name, types.RoleClaimType);
        identity.AddClaim(new Claim(types.UserIdClaimType, context.Match.UserId));
        identity.AddClaim(new Claim(ClaimTypes.Name, account.Name));
        foreach (var role in account.Roles) identity.AddClaim(new Claim(types.RoleClaimType, role));
        return new ClaimsPrincipal(identity);
    }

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
        Add(AppPasswordClaimTypes.PrincipalKind, match.PrincipalKind == AppPasswordPrincipalKind.ServiceAccount
            ? AppPasswordClaimTypes.ServiceAccountKind
            : AppPasswordClaimTypes.UserKind);
        // Whom the store judges while a connection or a stream is open (spec 0141, FR-012), and the roles an account can lose.
        if (match.IsStored) {
            Add(AppPasswordClaimTypes.Stored, "true");
            if (match.ServiceAccount is { Roles.Count: > 0 } account)
                Add(AppPasswordClaimTypes.ServiceAccountRoles, string.Join('\n', account.Roles));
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
