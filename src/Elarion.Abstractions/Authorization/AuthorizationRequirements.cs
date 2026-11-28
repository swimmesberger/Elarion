namespace Elarion.Abstractions.Authorization;

/// <summary>
/// The authorization requirements resolved for a handler: the requirements its attributes declare plus
/// whether a default-authorization policy applies. Built by
/// <c>AuthorizationDecorator&lt;TRequest, TResponse&gt;</c> and evaluated by an <see cref="IAuthorizer"/>.
/// </summary>
/// <param name="AllowAnonymous">When <see langword="true"/>, authorization is skipped entirely.</param>
/// <param name="RequireAuthenticated">When <see langword="true"/>, the principal must be authenticated.</param>
/// <param name="Permissions">Required permission values (each mapped to the configured permission claim type).</param>
/// <param name="Roles">Required roles.</param>
/// <param name="Claims">Required claims.</param>
/// <param name="Policies">Required named policy names.</param>
/// <param name="Resources">Resolved per-resource requirements (the resource id read from the request).</param>
/// <remarks>
/// Member-scoped permissions travel in <see cref="MemberPermissions"/>, an <c>init</c> property rather than a positional
/// parameter, so existing constructions keep compiling. An <see cref="IAuthorizer"/> must evaluate it like every other
/// requirement; one that ignores it lets a member-scoped handler through unchecked.
/// </remarks>
public readonly record struct AuthorizationRequirements(
    bool AllowAnonymous,
    bool RequireAuthenticated,
    IReadOnlyList<string> Permissions,
    IReadOnlyList<string> Roles,
    IReadOnlyList<RequireClaimAttribute> Claims,
    IReadOnlyList<string> Policies,
    IReadOnlyList<ResourceRequirement> Resources) {
    /// <summary>
    /// The concrete handler type these requirements guard, or <see langword="null"/> when they do not come from a
    /// handler (the client-event subscription path). Passed on to <see cref="AuthorizationContext.HandlerType"/> so
    /// an <see cref="IGlobalAuthorizationRule"/> or <see cref="IAuthorizationPolicy"/> can key off the handler's own
    /// attributes. It is context, not a requirement, so <see cref="HasAny"/> ignores it.
    /// </summary>
    public Type? HandlerType { get; init; }

    /// <summary>
    /// Resolved member-scoped permissions (<see cref="RequirePermissionForAttribute"/>), each satisfied by holding any
    /// one of its <see cref="MemberPermissionRequirement.Permissions"/>; all of them must be satisfied. Per-call state,
    /// like <see cref="Resources"/>: the permission is read from the request. An <see cref="IAuthorizer"/> evaluates
    /// them in <see cref="IAuthorizer.AuthorizeAsync"/>; <see cref="IAuthorizer.AuthorizeGateAsync"/> ignores them,
    /// because they depend on the payload. Never <see langword="null"/>.
    /// </summary>
    public IReadOnlyList<MemberPermissionRequirement> MemberPermissions {
        get => field ?? [];
        init;
    }

    /// <summary>Whether any requirement beyond "anonymous" is present.</summary>
    public bool HasAny =>
        RequireAuthenticated || Permissions.Count > 0 || Roles.Count > 0 || Claims.Count > 0
        || Policies.Count > 0 || Resources.Count > 0 || MemberPermissions.Count > 0;
}
