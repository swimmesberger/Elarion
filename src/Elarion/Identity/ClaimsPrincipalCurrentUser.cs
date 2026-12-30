using System.Security.Claims;
using Elarion.Abstractions.Authorization;
using Elarion.Abstractions.Identity;

namespace Elarion.Identity;

/// <summary>
/// The default, transport-neutral <see cref="ICurrentUser"/>: a scoped view over an authenticated
/// <see cref="ClaimsPrincipal"/>, with no ASP.NET dependency. Any transport (HTTP, JSON-RPC, MCP, gRPC,
/// console) seeds it with the caller's principal and handlers read it the same way.
/// </summary>
/// <remarks>
/// Holds the principal set by <see cref="Initialize"/>. The roles are materialized <b>lazily</b> on first access (then
/// cached); a claim check scans the principal's claims, which allocates nothing, instead of building a lookup of every
/// claim: a request reads a handful of claim types, and a principal carries a handful of claims. Seeding a fresh
/// instance per dispatch call is therefore free until a claim is read. Seed it through the
/// dispatch-scope rail — capture the principal into a <c>DispatchScopeContext</c> at the transport boundary
/// and the registered current-user initializer applies it — rather than calling <see cref="Initialize"/>
/// directly (which is internal).
/// <para>
/// When no principal has been seeded (e.g. a background delivery scope such as the in-memory integration-event pump or
/// the job worker, which run handlers off any request boundary), this instance behaves as an <b>anonymous</b>
/// caller — <see cref="IsAuthenticated"/> is <see langword="false"/>, <see cref="Roles"/> and the claim
/// accessors are empty, and <see cref="HasClaim"/> returns <see langword="false"/> — so an authorization or
/// feature-gate check <b>fails closed</b> (denies) rather than throwing. Only <see cref="UserId"/> still
/// throws, because the contract is non-nullable and there is genuinely no id for an anonymous caller;
/// authorization consults <see cref="IsAuthenticated"/> first, so it never reaches that path for an
/// unauthenticated caller.
/// </para>
/// </remarks>
/// <param name="options">How the principal's claims map to the user id, the e-mail and the roles.</param>
/// <param name="grants">
/// The host's permission grants, which <see cref="HoldsPermission"/> answers from with the permission claims; without
/// them (no authorization registered) a caller holds what its claims name.
/// </param>
public sealed class ClaimsPrincipalCurrentUser(ClaimsCurrentUserOptions options, IPermissionGrants? grants = null)
    : ICurrentUser {
    private static readonly ClaimsPrincipal AnonymousPrincipal = new(new ClaimsIdentity());

    private ClaimsPrincipal? _principal;
    private IReadOnlyList<string>? _roles;

    // When unseeded, expose an anonymous (unauthenticated, claim-less) principal so authorization and
    // feature-gate targeting fail closed instead of crashing background delivery scopes that never seed a user.
    private ClaimsPrincipal Principal => _principal ?? AnonymousPrincipal;

    /// <inheritdoc />
    public string UserId =>
        Principal.FindFirst(options.UserIdClaimType)?.Value
        ?? throw new InvalidOperationException($"User id claim '{options.UserIdClaimType}' is not set.");

    /// <inheritdoc />
    public string? Email => Principal.FindFirst(options.EmailClaimType)?.Value;

    /// <inheritdoc />
    public IReadOnlyList<string> Roles => _roles ??= ResolveRoles();

    /// <inheritdoc />
    public bool IsAuthenticated => Principal.Identity?.IsAuthenticated == true;

    /// <inheritdoc />
    public bool IsInRole(string role) {
        var roles = Roles;
        for (var i = 0; i < roles.Count; i++) {
            if (string.Equals(roles[i], role, StringComparison.Ordinal)) return true;
        }

        return false;
    }

    /// <inheritdoc />
    public bool HasClaim(string type, string value) {
        foreach (var claim in Principal.Claims) {
            if (Matches(claim, type) && string.Equals(claim.Value, value, StringComparison.Ordinal)) return true;
        }

        return false;
    }

    /// <inheritdoc />
    public bool HoldsPermission(string permission) {
        return (grants ?? PermissionGrants.None).Holds(this, permission);
    }

    /// <inheritdoc />
    public IEnumerable<string> GetClaimValues(string type) {
        List<string>? values = null;
        foreach (var claim in Principal.Claims) {
            if (Matches(claim, type)) (values ??= []).Add(claim.Value);
        }

        return values ?? (IEnumerable<string>)[];
    }

    /// <summary>
    /// Sets the principal this instance exposes. Roles are materialized lazily on first access, so this is cheap and
    /// is called once per dispatch scope by the current-user dispatch-scope initializer. Re-seeding with a
    /// <b>different</b> principal drops the cached roles so a reused scope (a per-connection dispatch scope whose
    /// connection identity was promoted mid-connection) never exposes the previous principal's roles; re-seeding the
    /// same instance stays free.
    /// </summary>
    /// <summary>The user <paramref name="principal"/> is, for code that has a principal and no scope that was seeded with it.</summary>
    /// <param name="principal">The principal.</param>
    /// <param name="options">The claim types the host reads.</param>
    /// <param name="grants">The host's grants, or <see langword="null"/> without authorization.</param>
    public static ClaimsPrincipalCurrentUser Of(
        ClaimsPrincipal principal, ClaimsCurrentUserOptions options, IPermissionGrants? grants = null) {
        ArgumentNullException.ThrowIfNull(principal);
        ArgumentNullException.ThrowIfNull(options);
        var user = new ClaimsPrincipalCurrentUser(options, grants);
        user.Initialize(principal);
        return user;
    }

    internal void Initialize(ClaimsPrincipal principal) {
        if (ReferenceEquals(_principal, principal)) return;

        _principal = principal;
        _roles = null;
    }

    private static bool Matches(Claim claim, string type) => string.Equals(claim.Type, type, StringComparison.Ordinal);

    private IReadOnlyList<string> ResolveRoles() {
        // A plain scan, not FindAll + LINQ: roles are read on every request that is authorized or traced.
        List<string>? roles = null;
        foreach (var claim in Principal.Claims) {
            if (!Matches(claim, options.RoleClaimType) || string.IsNullOrWhiteSpace(claim.Value)) continue;

            roles ??= [];
            if (roles.IndexOf(claim.Value) < 0) roles.Add(claim.Value);
        }

        if (roles is not null) return roles.ToArray();

        return IsAuthenticated ? options.DefaultRolesWhenAuthenticated.ToArray() : [];
    }
}
