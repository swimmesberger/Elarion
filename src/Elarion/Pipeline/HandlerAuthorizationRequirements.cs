using System.Reflection;
using System.Runtime.CompilerServices;
using Elarion.Abstractions.Authorization;
using Elarion.Abstractions.Pipeline;

namespace Elarion.Pipeline;

/// <summary>
/// Reads the authorization requirements a handler declares (<c>[RequirePermission]</c>, <c>[RequireRole]</c>,
/// <c>[RequireClaim]</c>, <c>[RequirePolicy]</c>, <c>[RequireAuthenticated]</c>, <c>[AllowAnonymous]</c>) off its
/// concrete type, once per type, and adds the operation's implicit requirement (ADR-0141). Shared by
/// <see cref="AuthorizationDecorator{TRequest,TResponse}"/>, <see cref="StreamAuthorizationDecorator{TRequest,TItem}"/>
/// and <see cref="AuthorizationGate"/> so all of them evaluate the same requirements.
/// </summary>
internal static class HandlerAuthorizationRequirements {
    // Parsed-from-attributes requirements are cached per concrete handler type, and so is the variant with the
    // operation's implicit permission: the permission is a compile-time constant of the handler's registration.
    private static readonly ConditionalWeakTable<Type, RequirementsBox> Cache = new();

    /// <summary>
    /// The requirements of the handler <paramref name="metadata"/> describes: what it declares, plus the implicit
    /// requirement when <paramref name="operationPermission"/> is set and the code does not run on behalf of the
    /// application (<see cref="ApplicationCall"/>).
    /// </summary>
    public static AuthorizationRequirements Resolve(HandlerMetadata metadata, string? operationPermission) {
        return Resolve(metadata.HandlerType, operationPermission, out _);
    }

    /// <summary>
    /// Resolves the requirements as <see cref="Resolve(HandlerMetadata, string?)"/> does, and how many
    /// <c>[RequirePermissionFor]</c> the handler declares, from the same cache entry. The member-scoped permissions
    /// themselves come from the generated bindings (they read the request); a decorator compares their count with this
    /// one, so a handler wired without its bindings denies instead of skipping the requirement.
    /// </summary>
    /// <param name="handlerType">The concrete handler type.</param>
    /// <param name="operationPermission">
    /// The operation's implicit permission (its name), which the generator passes when the handler declares no caller
    /// requirement of its own; <see langword="null"/> otherwise.
    /// </param>
    /// <param name="memberPermissionCount">The number of <c>[RequirePermissionFor]</c> the handler declares.</param>
    public static AuthorizationRequirements Resolve(
        Type handlerType, string? operationPermission, out int memberPermissionCount) {
        var box = Cache.GetValue(handlerType, static type => new RequirementsBox(
            Parse(type), type.GetCustomAttributes<RequirePermissionForAttribute>(true).Count()));
        memberPermissionCount = box.MemberPermissionCount;
        var parsed = box.Value;
        if (operationPermission is null || parsed.AllowAnonymous || ApplicationCall.IsActive)
            return parsed;

        // A box belongs to one handler type, and its registration passes one permission, so the first one is kept.
        return box.WithOperation ??= parsed with {
            RequireAuthenticated = true,
            Permissions = [..parsed.Permissions, operationPermission]
        };
    }

    private static AuthorizationRequirements Parse(Type handlerType) {
        var allowAnonymous = handlerType.GetCustomAttribute<AllowAnonymousAttribute>(true) is not null;
        var requireAuthenticated = handlerType.GetCustomAttribute<RequireAuthenticatedAttribute>(true) is not null;
        var permissions = handlerType.GetCustomAttributes<RequirePermissionAttribute>(true)
            .Select(static attribute => attribute.Permission).ToArray();
        var roles = handlerType.GetCustomAttributes<RequireRoleAttribute>(true)
            .Select(static attribute => attribute.Role).ToArray();
        var claims = handlerType.GetCustomAttributes<RequireClaimAttribute>(true).ToArray();
        var policies = handlerType.GetCustomAttributes<RequirePolicyAttribute>(true)
            .Select(static attribute => attribute.Policy).ToArray();

        return new AuthorizationRequirements(
            allowAnonymous,
            requireAuthenticated,
            permissions,
            roles,
            claims,
            policies,
            []) { HandlerType = handlerType };
    }

    // ConditionalWeakTable requires a reference-type value, so the requirements struct is boxed once per type.
    private sealed class RequirementsBox(AuthorizationRequirements value, int memberPermissionCount) {
        public AuthorizationRequirements Value { get; } = value;
        public int MemberPermissionCount { get; } = memberPermissionCount;
        public AuthorizationRequirements? WithOperation { get; set; }
    }
}
