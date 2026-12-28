using System.Security.Claims;
using Elarion.Abstractions.Identity;

namespace Elarion.AppPasswords;

/// <summary>
/// The sign-in check of app passwords, API tokens and service accounts (spec 0141, FR-012, FR-013): one that was revoked, has
/// expired or was replaced signs in no longer, and neither does one of a service account that is disabled, deleted or lost a role
/// the principal has.
/// </summary>
/// <remarks>
/// It knows a principal by the claims the authentication schemes add, and judges only what this store verified. Whether the person
/// behind an app password may still sign in is another check's to say.
/// </remarks>
internal sealed class AppPasswordSignInCheck(TimeProvider timeProvider, IAppPasswordStore? store = null) : ISignInCheck {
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

    private static bool Holds(ClaimsPrincipal principal, AppPasswordRecord? record, DateTimeOffset now) {
        if (record is null || record.ExpiresAt <= now) return false;
        if (record.PrincipalKind != AppPasswordPrincipalKind.ServiceAccount) return true;
        if (record.ServiceAccount is not { DisabledAt: null } account) return false;
        // Only a role that came from the account and that the principal uses: the application may have added or left out some.
        var had = principal.FindFirst(AppPasswordClaimTypes.ServiceAccountRoles)?.Value.Split('\n') ?? [];
        return Array.TrueForAll(had, role =>
            account.Roles.Contains(role, StringComparer.Ordinal) || !principal.IsInRole(role));
    }
}
