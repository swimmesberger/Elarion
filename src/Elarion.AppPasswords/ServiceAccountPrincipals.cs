using System.Security.Claims;
using Elarion.Abstractions.Authorization;
using Elarion.Identity;

namespace Elarion.AppPasswords;

/// <summary>The <see cref="IServiceAccountPrincipals"/> under the claim types the host's own readers use.</summary>
/// <param name="additions">What the application adds.</param>
/// <param name="user">The claim types of the id and the roles; the defaults on a host without a claims-based current user.</param>
/// <param name="grants">The claim type of a permission; the default on a host without authorization.</param>
internal sealed class ServiceAccountPrincipals(
    IEnumerable<IServiceAccountClaims> additions,
    ClaimsCurrentUserOptions? user = null,
    IPermissionGrants? grants = null) : IServiceAccountPrincipals {
    private readonly ClaimsCurrentUserOptions _user = user ?? new ClaimsCurrentUserOptions();
    private readonly IPermissionGrants _grants = grants ?? PermissionGrants.None;

    public async ValueTask<ClaimsPrincipal?> CreateAsync(ServiceAccount account, string authenticationType,
        CancellationToken cancellationToken = default) {
        ArgumentNullException.ThrowIfNull(account);
        ArgumentException.ThrowIfNullOrWhiteSpace(authenticationType);
        if (account.DisabledAt is not null) return null;

        var identity = new ClaimsIdentity(authenticationType, ClaimTypes.Name, _user.RoleClaimType);
        identity.AddClaim(new Claim(_user.UserIdClaimType, account.Id.ToString()));
        identity.AddClaim(new Claim(ClaimTypes.Name, account.Name));
        identity.AddClaim(new Claim(AppPasswordClaimTypes.PrincipalKind, AppPasswordClaimTypes.ServiceAccountKind));
        foreach (var role in account.Roles) identity.AddClaim(new Claim(_user.RoleClaimType, role));
        foreach (var permission in account.Permissions)
            identity.AddClaim(new Claim(_grants.PermissionClaimType, permission));

        foreach (var addition in additions)
            identity.AddClaims(await addition.GetAsync(account, cancellationToken).ConfigureAwait(false));
        return new ClaimsPrincipal(identity);
    }
}
