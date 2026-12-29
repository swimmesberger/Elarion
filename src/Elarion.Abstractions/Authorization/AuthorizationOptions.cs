namespace Elarion.Abstractions.Authorization;

/// <summary>
/// Options for the authorization building blocks, and the host's permission grants. Registered as a plain singleton —
/// the abstractions package deliberately has no <c>Microsoft.Extensions.Options</c> dependency.
/// </summary>
/// <remarks>
/// Every operation requires the permission named like it unless it declares otherwise (ADR-0141), so a host says who
/// holds permissions: <see cref="GrantAll"/> for a role that may do everything, <see cref="Grant"/> with the permission
/// sets the modules declare or a slice of the generated catalog, <see cref="GrantAllToAuthenticated"/> or
/// <see cref="GrantToAuthenticated"/> for every signed-in caller, or <see cref="GrantFromClaims"/> when the identity
/// provider issues permission claims. A permission nobody is granted refuses the call.
/// <para>
/// A value with a colon is the id of a permission set (<c>timeTracking:bookTime</c>, ADR-0217): the registered
/// <see cref="IPermissionGrants"/> expands it into the set's permissions as the running module declares them, and the
/// host refuses to start when no composed module declares it.
/// </para>
/// </remarks>
/// <example>
/// <code>
/// builder.Services.AddElarionAuthorization(grants => grants
///     .GrantAll("admin")
///     .Grant("employee", ElarionPermissionSets.TimeTracking.BookTime)
///     .Grant("viewer", ElarionPermissions.Queries)
///     .Grant("clerk", ElarionPermissions.Invoices.Commands));
/// </code>
/// </example>
public sealed class AuthorizationOptions : IPermissionGrants {
    /// <summary>
    /// The default of <see cref="PermissionClaimType"/> (<c>"permission"</c>) — the claim type an
    /// <c>ICurrentUser</c> that does not know the host's grants reads permissions from
    /// (<see cref="Identity.ICurrentUser.HoldsPermission"/>'s default), and <see cref="PermissionGrants.None"/>.
    /// </summary>
    public const string DefaultPermissionClaimType = "permission";

    /// <summary>The claim type <see cref="RequirePermissionAttribute"/> maps to. Defaults to <c>"permission"</c>.</summary>
    public string PermissionClaimType { get; set; } = DefaultPermissionClaimType;

    /// <summary>
    /// Format string for the forbidden message; <c>{0}</c> is the failed requirement. The default is a
    /// generic <c>"Access denied."</c> that deliberately omits <c>{0}</c>, so a forbidden caller never
    /// learns which permission/role/policy it lacks (consistent with the opaque feature-gate 404). The
    /// unmet requirement is still logged at debug level by the default authorizer; set a format
    /// containing <c>{0}</c> (e.g. <c>"Missing required permission: {0}"</c>) to echo it on the wire.
    /// </summary>
    public string ForbiddenMessageFormat { get; set; } = "Access denied.";

    /// <summary>Message returned when the principal is not authenticated.</summary>
    public string UnauthorizedMessage { get; set; } = "Authentication required.";

    /// <summary>
    /// Message of the not-found answer to a <c>[RequireResource(DenyAs = ResourceDenial.NotFound)]</c> denial. Keep it
    /// identical to the handler's own answer for a missing resource, or the two become distinguishable.
    /// </summary>
    public string ResourceNotFoundMessage { get; set; } = "The requested resource was not found.";

    private readonly Dictionary<string, HashSet<string>> _roleGrants = new(StringComparer.Ordinal);
    private readonly HashSet<string> _rolesHoldingEverything = new(StringComparer.Ordinal);
    private readonly HashSet<string> _authenticatedGrants = new(StringComparer.Ordinal);

    /// <summary>Whether every authenticated caller holds every permission (<see cref="GrantAllToAuthenticated"/>).</summary>
    public bool AuthenticatedHoldsEverything { get; private set; }

    /// <summary>
    /// Whether the host stated that its identity provider issues the permissions as claims (<see cref="GrantFromClaims"/>).
    /// Permission claims are honoured either way; the statement counts as a grant for the start check.
    /// </summary>
    public bool GrantsFromClaims { get; private set; }

    /// <summary>
    /// Whether the host grants any permission at all: to a role, to every authenticated caller, or through claims. A host
    /// without a grant logs a warning at start, because every operation that requires its permission refuses every
    /// caller (ADR-0141).
    /// </summary>
    public bool HasGrants =>
        _roleGrants.Count > 0 || _rolesHoldingEverything.Count > 0 || _authenticatedGrants.Count > 0
        || AuthenticatedHoldsEverything || GrantsFromClaims;

    /// <summary>
    /// Grants every permission to the callers in <paramref name="role"/>, including permissions no catalog lists: the
    /// one line an application template carries for its administrators.
    /// </summary>
    /// <param name="role">The role, compared ordinally with the caller's roles (<c>ICurrentUser.IsInRole</c>).</param>
    /// <returns>These options, for chaining.</returns>
    public AuthorizationOptions GrantAll(string role) {
        ArgumentException.ThrowIfNullOrEmpty(role);
        _rolesHoldingEverything.Add(role);
        return this;
    }

    /// <summary>
    /// Grants <paramref name="permissions"/> to the callers in <paramref name="role"/>: the permission sets the modules
    /// declare (<c>ElarionPermissionSets.TimeTracking.BookTime</c>), permissions, or a slice of the generated catalog
    /// (<c>ElarionPermissions.Queries</c>, "may read everything"; <c>ElarionPermissions.Invoices.Commands</c>, "may write
    /// invoices"), mixed in one call.
    /// </summary>
    /// <param name="role">The role, compared ordinally with the caller's roles.</param>
    /// <param name="permissions">
    /// The permissions and permission set ids (a value with a colon); repeated calls for one role add up.
    /// </param>
    /// <returns>These options, for chaining.</returns>
    public AuthorizationOptions Grant(string role, params IEnumerable<string> permissions) {
        ArgumentException.ThrowIfNullOrEmpty(role);
        ArgumentNullException.ThrowIfNull(permissions);
        if (!_roleGrants.TryGetValue(role, out var granted))
            _roleGrants[role] = granted = new HashSet<string>(StringComparer.Ordinal);
        foreach (var permission in permissions)
            if (!string.IsNullOrEmpty(permission))
                granted.Add(permission);
        return this;
    }

    /// <summary>
    /// Grants every permission to every authenticated caller: the posture of an application that distinguishes signed-in
    /// callers from anonymous ones and nothing more. An anonymous caller still holds nothing.
    /// </summary>
    /// <returns>These options, for chaining.</returns>
    public AuthorizationOptions GrantAllToAuthenticated() {
        AuthenticatedHoldsEverything = true;
        return this;
    }

    /// <summary>Grants <paramref name="permissions"/> to every authenticated caller.</summary>
    /// <param name="permissions">The permissions and permission set ids (a value with a colon); repeated calls add up.</param>
    /// <returns>These options, for chaining.</returns>
    public AuthorizationOptions GrantToAuthenticated(params IEnumerable<string> permissions) {
        ArgumentNullException.ThrowIfNull(permissions);
        foreach (var permission in permissions)
            if (!string.IsNullOrEmpty(permission))
                _authenticatedGrants.Add(permission);
        return this;
    }

    /// <summary>
    /// States that the identity provider issues the permissions as claims of <paramref name="claimType"/>, and sets
    /// <see cref="PermissionClaimType"/> to it. A caller holds a permission its claims name, as without this call; the
    /// statement is the host's grant, so the start check does not warn.
    /// </summary>
    /// <param name="claimType">The claim type that carries permissions. Defaults to <c>"permission"</c>.</param>
    /// <returns>These options, for chaining.</returns>
    public AuthorizationOptions GrantFromClaims(string claimType = DefaultPermissionClaimType) {
        ArgumentException.ThrowIfNullOrEmpty(claimType);
        PermissionClaimType = claimType;
        GrantsFromClaims = true;
        return this;
    }

    /// <summary>
    /// Whether the configured grants give <paramref name="permission"/> to an <b>authenticated</b> caller, as configured:
    /// a permission set a grant names is not expanded here. The <see cref="IPermissionGrants"/> that
    /// <c>AddElarionAuthorization</c> registers expands the sets the composed modules declare (ADR-0217); the permission
    /// checker and the SQL tier read that one. Claims are not consulted here.
    /// </summary>
    /// <param name="permission">The permission, for example <c>"invoices.create"</c>.</param>
    /// <param name="isInRole">Whether the caller is in a role, as <c>ICurrentUser.IsInRole</c> answers it.</param>
    /// <returns><see langword="true"/> when a grant covers the permission.</returns>
    public bool IsGranted(string permission, Func<string, bool> isInRole) {
        ArgumentNullException.ThrowIfNull(permission);
        ArgumentNullException.ThrowIfNull(isInRole);
        if (AuthenticatedHoldsEverything || _authenticatedGrants.Contains(permission))
            return true;

        foreach (var role in _rolesHoldingEverything)
            if (isInRole(role))
                return true;

        foreach (var (role, granted) in _roleGrants)
            if (granted.Contains(permission) && isInRole(role))
                return true;

        return false;
    }

    /// <inheritdoc />
    /// <remarks>As configured: a permission set a grant names is not expanded here.</remarks>
    public bool IsGrantedToAuthenticated(string permission) {
        ArgumentNullException.ThrowIfNull(permission);
        return AuthenticatedHoldsEverything || _authenticatedGrants.Contains(permission);
    }

    /// <inheritdoc />
    /// <remarks>As configured: a permission set a grant names is not expanded here.</remarks>
    public IReadOnlyList<string> RolesGranted(string permission) {
        ArgumentNullException.ThrowIfNull(permission);
        var roles = new SortedSet<string>(_rolesHoldingEverything, StringComparer.Ordinal);
        foreach (var (role, granted) in _roleGrants)
            if (granted.Contains(permission))
                roles.Add(role);
        return [.. roles];
    }

    /// <summary>The roles that hold every permission.</summary>
    public IReadOnlyCollection<string> RolesHoldingEverything => [.. _rolesHoldingEverything];

    /// <summary>What each role is granted, as configured: a permission set by its id, not by its permissions.</summary>
    public IReadOnlyDictionary<string, IReadOnlyCollection<string>> RoleGrants =>
        _roleGrants.ToDictionary(static grant => grant.Key, static IReadOnlyCollection<string> (grant) => [.. grant.Value],
            StringComparer.Ordinal);

    /// <summary>What every signed-in person is granted, as configured.</summary>
    public IReadOnlyCollection<string> AuthenticatedGrants => [.. _authenticatedGrants];
}
