using Elarion.Abstractions.Authorization;
using Elarion.Abstractions.Identity;

namespace Elarion.Authorization;

/// <summary>
/// The default <see cref="IPermissionChecker"/>: an authenticated caller holds a permission when the host grants it
/// (<see cref="AuthorizationOptions.GrantAll"/>, <see cref="AuthorizationOptions.Grant"/> and the grants to every
/// authenticated caller) or when it carries a claim of <see cref="AuthorizationOptions.PermissionClaimType"/> with that
/// exact value. An anonymous caller holds nothing; a permission nobody is granted refuses the call (ADR-0141).
/// </summary>
/// <remarks>
/// Registered as its own scoped service by <c>AddElarionAuthorization()</c>, so a replacement checker can take it as
/// its inner check (see the example on <see cref="IPermissionChecker"/>).
/// </remarks>
/// <param name="user">The current principal.</param>
/// <param name="options">The configured permission claim type and grants.</param>
public sealed class ClaimsPermissionChecker(ICurrentUser user, AuthorizationOptions options) : IPermissionChecker {
    /// <inheritdoc />
    public bool Holds(string permission) {
        ArgumentNullException.ThrowIfNull(permission);
        return user.IsAuthenticated
               && (options.IsGranted(permission, user.IsInRole) || user.HasClaim(options.PermissionClaimType, permission));
    }
}
