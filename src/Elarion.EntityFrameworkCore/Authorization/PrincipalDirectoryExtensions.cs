using Elarion.Abstractions.Authorization;

namespace Elarion.EntityFrameworkCore.Authorization;

/// <summary>
/// The questions an application asks its <see cref="IPrincipalDirectory{TKey}"/> directly: who holds a permission, who
/// is in a role — mention candidates, assignees, the readers of a notification. They read the same effective roles and
/// claims the resource rules invert, so the answer agrees with the principal <c>ICurrentUser</c> sees.
/// </summary>
/// <remarks>
/// Each returns a composable query of principal ids, so it joins into the caller's statement: filter the candidates the
/// application cares about (active accounts, staff) with it rather than materializing it.
/// </remarks>
/// <example>
/// <code>
/// var assignees = await db.Users
///     .Where(u =&gt; u.IsActive &amp;&amp; directory.HoldersOf("requests.handle").Contains(u.Id))
///     .ToListAsync(ct);
/// </code>
/// </example>
public static class PrincipalDirectoryExtensions {
    /// <summary>
    /// The principals holding <paramref name="permission"/>, each once: those holding it as a permission claim, directly
    /// or through a role's claims, and the members of every role the host's grants give it to, with permission sets
    /// expanded (<see cref="IPrincipalDirectory{TKey}.Grants"/>, ADR-0217) — whom the default permission checker lets
    /// call an operation that requires it.
    /// </summary>
    /// <param name="directory">The principal directory.</param>
    /// <param name="permission">The permission, as <c>[RequirePermission]</c> spells it (<c>"{resource}.{verb}"</c>).</param>
    /// <typeparam name="TKey">The principal id type.</typeparam>
    /// <exception cref="NotSupportedException">
    /// The grants give the permission to every authenticated caller, so every principal holds it; the directory lists
    /// no principals of its own. Filter the candidates without asking who holds it.
    /// </exception>
    public static IQueryable<TKey> HoldersOf<TKey>(this IPrincipalDirectory<TKey> directory, string permission)
        where TKey : notnull {
        ArgumentNullException.ThrowIfNull(directory);
        ArgumentException.ThrowIfNullOrEmpty(permission);
        return (HoldersOrEveryone(directory, permission)
                ?? throw new NotSupportedException(
                    $"Every authenticated caller is granted '{permission}', so every principal holds it; filter the "
                    + "candidates without asking who holds it."))
            .Distinct();
    }

    /// <summary>The principals in <paramref name="role"/>, each once. Role names compare ordinally, as <c>IsInRole</c> does.</summary>
    /// <param name="directory">The principal directory.</param>
    /// <param name="role">The role name.</param>
    /// <typeparam name="TKey">The principal id type.</typeparam>
    public static IQueryable<TKey> MembersOf<TKey>(this IPrincipalDirectory<TKey> directory, string role)
        where TKey : notnull {
        ArgumentNullException.ThrowIfNull(directory);
        ArgumentException.ThrowIfNullOrEmpty(role);
        return directory.Roles
            .Where(membership => membership.Role == role)
            .Select(membership => membership.PrincipalId)
            .Distinct();
    }

    // The holders of a permission as a query, or null when the grants give it to every authenticated caller (then every
    // principal holds it). Shared by HoldersOf and the inverse of QueryAuthorizers.WhenPermission, so both agree.
    internal static IQueryable<TKey>? HoldersOrEveryone<TKey>(IPrincipalDirectory<TKey> directory, string permission)
        where TKey : notnull {
        var grants = directory.Grants;
        if (grants.IsGrantedToAuthenticated(permission)) return null;

        var claimType = grants.PermissionClaimType;
        var holders = directory.Claims
            .Where(claim => claim.Type == claimType && claim.Value == permission)
            .Select(claim => claim.PrincipalId);
        var roles = grants.RolesGranted(permission).ToArray();
        if (roles.Length == 0) return holders;

        // Enumerable.Contains, spelled out: an array's Contains binds to the span overload in an expression tree, which
        // a query provider cannot translate.
        return holders.Concat(directory.Roles
            .Where(membership => Enumerable.Contains(roles, membership.Role))
            .Select(membership => membership.PrincipalId));
    }
}
