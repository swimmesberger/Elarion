using System.Security.Claims;
using Elarion.Abstractions.Authorization;
using Elarion.Abstractions.Identity;

namespace Elarion.AppPasswords;

/// <summary>
/// The sign-in check of app passwords, API tokens and service accounts (spec 0141, FR-012, FR-013): one that was revoked, has
/// expired or was replaced signs in no longer, and neither does one of a service account that is disabled, deleted, refuses app
/// passwords or lost a role or a permission the principal has.
/// </summary>
/// <remarks>
/// It knows a principal by the claims the authentication schemes add, and judges only what this store verified. Whether the person
/// behind an app password may still sign in is another check's to say.
/// </remarks>
internal sealed class AppPasswordSignInCheck(TimeProvider timeProvider, IAppPasswordStore? store = null,
    IPermissionGrants? grants = null) : ISignInCheck {
    private readonly string _permissionClaimType = (grants ?? PermissionGrants.None).PermissionClaimType;

    /// <inheritdoc />
    public async ValueTask<IReadOnlyCollection<ClaimsPrincipal>> FindEndedAsync(IReadOnlyList<ClaimsPrincipal> principals,
        CancellationToken cancellationToken) {
        var signedIn = new List<(ClaimsPrincipal Principal, Guid Id)>();
        foreach (var principal in principals)
            if (principal.HasClaim(static claim => claim.Type == AppPasswordClaimTypes.Stored)
                && Guid.TryParse(principal.FindFirst(AppPasswordClaimTypes.Id)?.Value, out var id))
                signedIn.Add((principal, id));
        if (signedIn.Count == 0 || store is null) return [];

        var records = (await store.FindManyAsync(signedIn.Select(static each => each.Id).Distinct().ToArray(), cancellationToken)
            .ConfigureAwait(false)).ToDictionary(static record => record.Id);
        var now = timeProvider.GetUtcNow();
        return signedIn.Where(each => !Holds(each.Principal, records.GetValueOrDefault(each.Id), now))
            .Select(static each => each.Principal).ToArray();
    }

    private bool Holds(ClaimsPrincipal principal, AppPasswordRecord? record, DateTimeOffset now) {
        if (record is null || record.ExpiresAt <= now) return false;
        if (record.PrincipalKind != AppPasswordPrincipalKind.ServiceAccount) return true;
        if (record.ServiceAccount is not { DisabledAt: null, AllowsAppPasswords: true } account) return false;
        // Only what came from the account and what the principal uses: the application may have added or left out some.
        return Array.TrueForAll(Had(AppPasswordClaimTypes.ServiceAccountRoles), role =>
                   account.Roles.Contains(role, StringComparer.Ordinal) || !principal.IsInRole(role))
               && Array.TrueForAll(Had(AppPasswordClaimTypes.ServiceAccountPermissions), permission =>
                   account.Permissions.Contains(permission, StringComparer.Ordinal)
                   || !principal.HasClaim(_permissionClaimType, permission));

        string[] Had(string claimType) {
            return principal.FindFirst(claimType)?.Value.Split('\n') ?? [];
        }
    }
}
