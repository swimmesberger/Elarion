using Elarion.Abstractions.Identity;

namespace Elarion.Abstractions.Authorization;

/// <summary>
/// The host's permission grants as data: which roles, and whether every authenticated caller, hold a permission by a
/// grant, with permission sets expanded as the running modules define them (ADR-0217). The default permission checker,
/// the permission gates of row rules (<c>[ResourceFilter].BypassPermission</c>, on EF Core also
/// <c>QueryAuthorizers.WhenPermission</c>) and their inverse all read it, so they decide by the same grants.
/// </summary>
/// <remarks>
/// Registered as a singleton by <c>AddElarionAuthorization</c>. It answers the grants only; a caller's effective
/// permissions are these grants and its permission claims together (<see cref="PermissionGrantsExtensions.Holds"/>).
/// </remarks>
public interface IPermissionGrants {
    /// <summary>The claim type the identity provider issues permissions as (<c>"permission"</c> by default).</summary>
    string PermissionClaimType { get; }

    /// <summary>
    /// Whether the grants give <paramref name="permission"/> to an <b>authenticated</b> caller in the roles
    /// <paramref name="isInRole"/> answers for. Claims are not consulted, and the caller is not checked for being
    /// authenticated.
    /// </summary>
    /// <param name="permission">The permission, for example <c>"invoices.create"</c>.</param>
    /// <param name="isInRole">Whether the caller is in a role, as <c>ICurrentUser.IsInRole</c> answers it.</param>
    /// <returns><see langword="true"/> when a grant covers the permission.</returns>
    bool IsGranted(string permission, Func<string, bool> isInRole);

    /// <summary>Whether every authenticated caller holds <paramref name="permission"/> by a grant.</summary>
    /// <param name="permission">The permission.</param>
    /// <returns><see langword="true"/> when a grant to every authenticated caller covers it.</returns>
    bool IsGrantedToAuthenticated(string permission);

    /// <summary>
    /// The roles whose grants cover <paramref name="permission"/>, the roles that hold everything included, ordinally
    /// sorted: the members of these roles hold it, as the inverse of a permission gate lists them.
    /// </summary>
    /// <param name="permission">The permission.</param>
    /// <returns>The roles; empty when no role is granted it.</returns>
    IReadOnlyList<string> RolesGranted(string permission);

    /// <summary>
    /// Whether the permission set <paramref name="permissionSet"/> (<c>{module}:{name}</c>) contains
    /// <paramref name="permission"/>, as the running module declares the set. A <see cref="PermissionCeiling"/> that
    /// names a set reads it.
    /// </summary>
    /// <remarks>
    /// A default interface member so existing implementers keep compiling; the default knows no set and answers
    /// <see langword="false"/>, so a ceiling that names a set admits less, never more.
    /// </remarks>
    /// <param name="permissionSet">The set id.</param>
    /// <param name="permission">The permission.</param>
    /// <returns><see langword="true"/> when the set contains the permission.</returns>
    bool SetContains(string permissionSet, string permission) {
        return false;
    }
}

/// <summary>Grants that give nothing, and the one composition of grants and permission claims.</summary>
public static class PermissionGrantsExtensions {
    /// <summary>
    /// Whether <paramref name="user"/> holds <paramref name="permission"/>: an authenticated caller to whom the grants
    /// give it, or who carries a permission claim naming it, and whose <see cref="PermissionCeiling"/>, if it carries
    /// one, admits it. An anonymous caller holds nothing. The default permission checker and the default current user
    /// answer exactly this.
    /// </summary>
    /// <param name="grants">The host's grants.</param>
    /// <param name="user">The caller.</param>
    /// <param name="permission">The permission.</param>
    /// <returns><see langword="true"/> when the caller holds the permission.</returns>
    public static bool Holds(this IPermissionGrants grants, ICurrentUser user, string permission) {
        ArgumentNullException.ThrowIfNull(grants);
        ArgumentNullException.ThrowIfNull(user);
        ArgumentNullException.ThrowIfNull(permission);
        return user.IsAuthenticated
               && (grants.IsGranted(permission, user.IsInRole) || user.HasClaim(grants.PermissionClaimType, permission))
               && PermissionCeiling.Admits(user, grants, permission);
    }
}

/// <summary>Well-known grant tables.</summary>
public static class PermissionGrants {
    /// <summary>
    /// No grant at all, with the default permission claim type: a caller holds what its permission claims name. What a
    /// principal directory answers when the host registered no authorization.
    /// </summary>
    public static IPermissionGrants None { get; } = new NoGrants();

    private sealed class NoGrants : IPermissionGrants {
        public string PermissionClaimType => AuthorizationOptions.DefaultPermissionClaimType;

        public bool IsGranted(string permission, Func<string, bool> isInRole) {
            return false;
        }

        public bool IsGrantedToAuthenticated(string permission) {
            return false;
        }

        public IReadOnlyList<string> RolesGranted(string permission) {
            return [];
        }
    }
}
