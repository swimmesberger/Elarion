using Elarion.Abstractions.Authorization;
using Elarion.Abstractions.Identity;

namespace Elarion.Authorization;

/// <summary>
/// The default <see cref="IPermissionChecker"/>: an authenticated caller holds a permission when the host grants it
/// (<see cref="AuthorizationOptions.GrantAll"/>, <see cref="AuthorizationOptions.Grant"/> and the grants to every
/// authenticated caller, with permission sets expanded) or when it carries a claim of the permission claim type with
/// that exact value. An anonymous caller holds nothing; a permission nobody is granted refuses the call (ADR-0141).
/// </summary>
/// <remarks>
/// Registered as its own scoped service by <c>AddElarionAuthorization()</c>, so a replacement checker can take it as
/// its inner check (see the example on <see cref="IPermissionChecker"/>). It decides as
/// <see cref="ICurrentUser.HoldsPermission"/> of the default current user does, which the SQL tier's permission gates
/// ask.
/// </remarks>
/// <param name="user">The current principal.</param>
/// <param name="grants">The host's grants: the registered <see cref="IPermissionGrants"/>, or the options as configured.</param>
public sealed class ClaimsPermissionChecker(ICurrentUser user, IPermissionGrants grants) : IPermissionChecker {
    /// <inheritdoc />
    public bool Holds(string permission) {
        return grants.Holds(user, permission);
    }
}
