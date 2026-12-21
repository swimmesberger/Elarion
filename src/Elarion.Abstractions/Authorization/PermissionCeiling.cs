using Elarion.Abstractions.Identity;

namespace Elarion.Abstractions.Authorization;

/// <summary>
/// The permission ceiling (ADR-0237): the permissions and permission sets a principal names in
/// <see cref="ClaimType"/> claims, beyond which it holds nothing. A caller with a ceiling holds a permission only when
/// its user holds it and the ceiling names it, directly or through a permission set, and it passes only operations that
/// require a permission. An API token sets one; any authentication scheme may, for example one that maps an OAuth
/// token's scopes.
/// </summary>
/// <remarks>
/// <see cref="PermissionGrantsExtensions.Holds"/> applies it, so the default permission checker, the default current
/// user and the SQL tier's permission gates agree; the core registration cuts a host's own
/// <see cref="IPermissionChecker"/> to it as well.
/// </remarks>
public static class PermissionCeiling {
    /// <summary>The claim type of a ceiling entry: <c>elarion:permission-ceiling</c>, one claim per permission or set.</summary>
    public const string ClaimType = "elarion:permission-ceiling";

    /// <summary>
    /// The value of a <see cref="ClaimType"/> claim that names nothing: a principal whose only ceiling claim has it holds no
    /// permission at all (ADR-0256). A scheme adds it for a credential that names no permission, because a principal without
    /// any ceiling claim has no ceiling.
    /// </summary>
    public const string Nothing = "";

    /// <summary>Whether <paramref name="user"/> carries a ceiling: at least one <see cref="ClaimType"/> claim.</summary>
    /// <param name="user">The caller.</param>
    /// <returns><see langword="true"/> when the caller's permissions are cut to a ceiling.</returns>
    public static bool Applies(ICurrentUser user) {
        ArgumentNullException.ThrowIfNull(user);
        foreach (var _ in user.GetClaimValues(ClaimType))
            return true;

        return false;
    }

    /// <summary>
    /// Whether the ceiling of <paramref name="user"/> lets it hold <paramref name="permission"/>: always when it carries
    /// no ceiling, otherwise when a ceiling claim names the permission or a permission set that contains it.
    /// </summary>
    /// <param name="user">The caller.</param>
    /// <param name="grants">
    /// The host's grants, which expand a permission set; without them a set in the ceiling admits nothing, so the caller
    /// holds less, never more.
    /// </param>
    /// <param name="permission">The permission.</param>
    /// <returns><see langword="true"/> when the ceiling admits the permission.</returns>
    public static bool Admits(ICurrentUser user, IPermissionGrants? grants, string permission) {
        ArgumentNullException.ThrowIfNull(user);
        ArgumentNullException.ThrowIfNull(permission);
        var ceiling = false;
        foreach (var name in user.GetClaimValues(ClaimType)) {
            ceiling = true;
            // Nothing names no permission, not even one a host declares with an empty name.
            if (name.Length == 0) continue;
            if (string.Equals(name, permission, StringComparison.Ordinal)) return true;
            if (grants is not null && PermissionSetAttribute.IsSetId(name) && grants.SetContains(name, permission))
                return true;
        }

        return !ceiling;
    }
}
