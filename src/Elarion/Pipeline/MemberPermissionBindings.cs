using Elarion.Abstractions.Authorization;

namespace Elarion.Pipeline;

/// <summary>
/// Resolves a handler's member-scoped permissions (<c>[RequirePermissionFor]</c>) for one request from the generated
/// <see cref="MemberPermissionBinding{TRequest}"/>s and merges them into the requirements the authorizer evaluates.
/// Shared by the unary and the stream authorization decorators.
/// </summary>
internal static class MemberPermissionBindings {
    // Stands for a declared [RequirePermissionFor] without its generated binding: nothing satisfies it.
    private static readonly MemberPermissionRequirement Unbound = new("(unbound)", null, []);

    /// <summary>
    /// Returns <paramref name="requirements"/> with the member-scoped permissions of <paramref name="request"/>.
    /// <paramref name="declared"/> is how many <c>[RequirePermissionFor]</c> the handler declares
    /// (<see cref="HandlerAuthorizationRequirements.Resolve(Type, string?, out int)"/>). A handler that declares more than it
    /// has bindings — a pipeline built by hand rather
    /// than by the generated registration — gets a requirement nothing satisfies for each missing one, so the call is
    /// denied (Unauthorized or Forbidden, as the authorizer decides) instead of skipping the check.
    /// </summary>
    public static AuthorizationRequirements Apply<TRequest>(
        AuthorizationRequirements requirements,
        int declared,
        IReadOnlyList<MemberPermissionBinding<TRequest>>? bindings,
        TRequest request) {
        var bound = bindings?.Count ?? 0;
        if (declared == 0 && bound == 0) return requirements;

        var resolved = new MemberPermissionRequirement[Math.Max(declared, bound)];
        for (var i = 0; i < bound; i++) resolved[i] = bindings![i].Resolve(request);

        for (var i = bound; i < resolved.Length; i++) resolved[i] = Unbound;

        return requirements with { MemberPermissions = resolved };
    }
}
