namespace Elarion.Abstractions.Dispatch;

/// <summary>
/// What a client may know about an operation before calling it: the requirements it can evaluate against its own
/// session snapshot, and the operation's <see cref="ClientTagAttribute"/> hints. The generated handler registration
/// computes it at compile time and attaches it to the <see cref="OperationRoute"/>; the RPC schema export writes it
/// per method (<c>module</c>, <c>requires</c>, <c>tags</c>).
/// </summary>
/// <remarks>
/// It is a UX projection of the handler's declarations, never enforcement: the authorization decorator decides every
/// call. A member-scoped permission (<see cref="MemberPermissions"/>) is evaluable when the client has the call's params.
/// A declared requirement the client cannot evaluate — a named policy, a claim, a resource check — shows up only
/// as <see cref="HasServerChecks"/>. What the handler does not declare is invisible here: an
/// <c>IGlobalAuthorizationRule</c>, a feature gate, or a business rule can still refuse a call this metadata allows.
/// </remarks>
public sealed record OperationClientMetadata {
    private static readonly IReadOnlyDictionary<string, string> NoTags = new Dictionary<string, string>();

    /// <summary>
    /// The module the operation belongs to (its <c>[AppModule]</c> name), or <see langword="null"/> for an operation
    /// under no module. The schema writes it per method, and an export filtered to one module keeps that module's
    /// operations; the operation name on the wire does not change with it (ADR-0162).
    /// </summary>
    public string? Module { get; init; }

    /// <summary>The handler is <c>[AllowAnonymous]</c>: any caller may call it, and no other requirement applies.</summary>
    public bool AllowAnonymous { get; init; }

    /// <summary>
    /// The caller must be authenticated: true for every operation that is not <c>[AllowAnonymous]</c>, since an
    /// operation without a declaration requires its own permission (ADR-0141).
    /// </summary>
    public bool RequiresAuthentication { get; init; }

    /// <summary>
    /// The permissions the handler requires, all of them (<c>[RequirePermission]</c>, or the operation's own name when it
    /// declares no requirement), in ordinal order. A <c>[RequirePermission]</c> with alternatives is in
    /// <see cref="AnyOfPermissions"/> instead.
    /// </summary>
    public IReadOnlyList<string> Permissions { get; init; } = [];

    /// <summary>
    /// The <c>[RequirePermission]</c> declarations that name alternatives (<c>AnyOf</c>), in declaration order: of each
    /// list the caller needs any one permission, and every list must be satisfied. The permission the declaration itself
    /// names comes first.
    /// </summary>
    public IReadOnlyList<IReadOnlyList<string>> AnyOfPermissions { get; init; } = [];

    /// <summary>The roles the handler requires, all of them (<c>[RequireRole]</c>), in ordinal order.</summary>
    public IReadOnlyList<string> Roles { get; init; } = [];

    /// <summary>
    /// The member-scoped permissions the handler requires, all of them (<c>[RequirePermissionFor]</c>), in declaration
    /// order. A client decides each from the call's params; the schema export turns the member path and the enum member
    /// names into their wire forms.
    /// </summary>
    public IReadOnlyList<ClientMemberPermission> MemberPermissions { get; init; } = [];

    /// <summary>
    /// The handler declares a requirement only the server can evaluate: <c>[RequirePolicy]</c>,
    /// <c>[RequireClaim]</c> or <c>[RequireResource]</c>. A client treats the operation as possibly refused. Global
    /// authorization rules are not declarations of the handler and never set it.
    /// </summary>
    public bool HasServerChecks { get; init; }

    /// <summary>The operation's <see cref="ClientTagAttribute"/> hints by key.</summary>
    public IReadOnlyDictionary<string, string> Tags { get; init; } = NoTags;
}

