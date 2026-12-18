using Elarion.Abstractions.Authorization;

namespace Elarion.Authorization;

/// <summary>
/// The registered <see cref="IPermissionGrants"/>: the host's grants with every permission set they name expanded into
/// the permissions the running module declares for it (ADR-0217). The expansion happens once, when the container builds
/// it, so a permission check costs what it cost before sets existed: a set lookup per granted role.
/// </summary>
internal sealed class HostPermissionGrants : IPermissionGrants {
    private readonly Dictionary<string, HashSet<string>> _roleGrants = new(StringComparer.Ordinal);
    private readonly Dictionary<string, HashSet<string>> _sets = new(StringComparer.Ordinal);
    private readonly string[] _rolesHoldingEverything;
    private readonly HashSet<string> _authenticatedGrants;
    private readonly bool _authenticatedHoldsEverything;

    public HostPermissionGrants(AuthorizationOptions options, IPermissionCatalog catalog) {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(catalog);
        PermissionClaimType = options.PermissionClaimType;
        _authenticatedHoldsEverything = options.AuthenticatedHoldsEverything;
        _rolesHoldingEverything = [.. options.RolesHoldingEverything.Order(StringComparer.Ordinal)];

        var sets = new Dictionary<string, PermissionSetEntry>(StringComparer.Ordinal);
        foreach (var set in catalog.PermissionSets)
            if (sets.TryAdd(set.Id, set))
                _sets[set.Id] = new HashSet<string>(set.Permissions, StringComparer.Ordinal);
        var unknown = new SortedSet<string>(StringComparer.Ordinal);

        foreach (var (role, granted) in options.RoleGrants)
            _roleGrants[role] = Expand(granted, sets, unknown);
        _authenticatedGrants = Expand(options.AuthenticatedGrants, sets, unknown);
        UnknownSets = [.. unknown];
        DeclaredSets = [.. sets.Keys.Order(StringComparer.Ordinal)];
    }

    /// <inheritdoc />
    public string PermissionClaimType { get; }

    /// <summary>The set ids the grants name that no enabled module declares, ordinally sorted; the start check reads them.</summary>
    public IReadOnlyList<string> UnknownSets { get; }

    /// <summary>The set ids the enabled modules declare, ordinally sorted, for the start check's message.</summary>
    public IReadOnlyList<string> DeclaredSets { get; }

    /// <inheritdoc />
    public bool IsGranted(string permission, Func<string, bool> isInRole) {
        ArgumentNullException.ThrowIfNull(permission);
        ArgumentNullException.ThrowIfNull(isInRole);
        if (IsGrantedToAuthenticated(permission)) return true;

        foreach (var role in _rolesHoldingEverything)
            if (isInRole(role))
                return true;

        foreach (var (role, granted) in _roleGrants)
            if (granted.Contains(permission) && isInRole(role))
                return true;

        return false;
    }

    /// <inheritdoc />
    public bool IsGrantedToAuthenticated(string permission) {
        ArgumentNullException.ThrowIfNull(permission);
        return _authenticatedHoldsEverything || _authenticatedGrants.Contains(permission);
    }

    /// <inheritdoc />
    public bool SetContains(string permissionSet, string permission) {
        ArgumentNullException.ThrowIfNull(permissionSet);
        ArgumentNullException.ThrowIfNull(permission);
        return _sets.TryGetValue(permissionSet, out var permissions) && permissions.Contains(permission);
    }

    /// <inheritdoc />
    public IReadOnlyList<string> RolesGranted(string permission) {
        ArgumentNullException.ThrowIfNull(permission);
        var roles = new SortedSet<string>(_rolesHoldingEverything, StringComparer.Ordinal);
        foreach (var (role, granted) in _roleGrants)
            if (granted.Contains(permission))
                roles.Add(role);
        return [.. roles];
    }

    /// <summary>The effective grants per role, sets expanded, for the grant snapshot: role → sorted permissions.</summary>
    public IReadOnlyDictionary<string, IReadOnlyList<string>> RolePermissions() {
        return _roleGrants
            .OrderBy(pair => pair.Key, StringComparer.Ordinal)
            .ToDictionary(
                pair => pair.Key,
                pair => (IReadOnlyList<string>)[.. pair.Value.Order(StringComparer.Ordinal)],
                StringComparer.Ordinal);
    }

    /// <summary>The roles granted every permission, ordinally sorted.</summary>
    public IReadOnlyList<string> RolesHoldingEverything => _rolesHoldingEverything;

    /// <summary>The permissions granted to every authenticated caller, sets expanded, ordinally sorted.</summary>
    public IReadOnlyList<string> AuthenticatedPermissions => [.. _authenticatedGrants.Order(StringComparer.Ordinal)];

    /// <summary>Whether every authenticated caller holds every permission.</summary>
    public bool AuthenticatedHoldsEverything => _authenticatedHoldsEverything;

    // A permission stays itself; a set id becomes the set's permissions, or nothing when no enabled module declares it
    // (the start check refuses that unless the set's module is switched off).
    private static HashSet<string> Expand(
        IEnumerable<string> values, Dictionary<string, PermissionSetEntry> sets, SortedSet<string> unknown) {
        var permissions = new HashSet<string>(StringComparer.Ordinal);
        foreach (var value in values) {
            if (!PermissionSetAttribute.IsSetId(value)) {
                permissions.Add(value);
                continue;
            }

            if (sets.TryGetValue(value, out var set))
                permissions.UnionWith(set.Permissions);
            else
                unknown.Add(value);
        }

        return permissions;
    }
}
