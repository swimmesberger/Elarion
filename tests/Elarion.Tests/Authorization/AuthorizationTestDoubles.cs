using Elarion.Abstractions;
using Elarion.Abstractions.Authorization;
using Elarion.Abstractions.Identity;

namespace Elarion.Tests.Authorization;

/// <summary>A configurable <see cref="ICurrentUser"/> test double — no ASP.NET, proving transport neutrality.</summary>
internal sealed class FakeCurrentUser : ICurrentUser {
    public string UserId { get; init; } = "user-1";
    public string? Email { get; init; }
    public IReadOnlyList<string> Roles { get; init; } = [];
    public bool IsAuthenticated { get; init; }
    public IReadOnlyList<(string Type, string Value)> Claims { get; init; } = [];

    /// <summary>The host's grants the user is held to, as <c>ClaimsPrincipalCurrentUser</c> is; claims only when unset.</summary>
    public IPermissionGrants? Grants { get; init; }

    public bool HoldsPermission(string permission) {
        return (Grants ?? PermissionGrants.None).Holds(this, permission);
    }

    public bool IsInRole(string role) {
        return Roles.Contains(role, StringComparer.Ordinal);
    }

    public bool HasClaim(string type, string value) {
        return Claims.Any(claim => claim.Type == type && claim.Value == value);
    }

    public IEnumerable<string> GetClaimValues(string type) {
        return Claims.Where(claim => claim.Type == type).Select(claim => claim.Value);
    }
}

/// <summary>A configurable <see cref="IResourceAuthorizer"/> that records its calls.</summary>
internal sealed class StubResourceAuthorizer(bool allow = true) : IResourceAuthorizer {
    public List<ResourceAuthorizationContext> Calls { get; } = [];

    public ValueTask<bool> AuthorizeResourceAsync(ResourceAuthorizationContext context, CancellationToken ct) {
        Calls.Add(context);
        return ValueTask.FromResult(allow);
    }
}

/// <summary>A pass-through inner handler that records whether it ran and returns a fixed response.</summary>
internal sealed class StubInnerHandler<TRequest, TResponse>(TResponse response) : IHandler<TRequest, TResponse> {
    public bool WasInvoked { get; private set; }

    public ValueTask<TResponse> HandleAsync(TRequest request, CancellationToken ct) {
        WasInvoked = true;
        return ValueTask.FromResult(response);
    }
}

/// <summary>A named policy that asserts the request flows through as the resource and checks an "age" claim.</summary>
[AuthorizationPolicy("AtLeast21")]
internal sealed class AtLeast21Policy : IAuthorizationPolicy {
    public object? LastResource { get; private set; }

    public ValueTask<bool> EvaluateAsync(AuthorizationContext context, CancellationToken ct) {
        LastResource = context.Resource;
        var satisfied = context.User.GetClaimValues("age")
            .Any(value => int.TryParse(value, out var age) && age >= 21);
        return ValueTask.FromResult(satisfied);
    }
}

/// <summary>A global rule that records its invocation order and returns a fixed outcome.</summary>
internal sealed class RecordingGlobalRule(AppError? error, List<string> calls, string name)
    : IGlobalAuthorizationRule {
    public AuthorizationContext? LastContext { get; private set; }

    public ValueTask<AppError?> EvaluateAsync(AuthorizationContext context, CancellationToken ct) {
        LastContext = context;
        calls.Add(name);
        return ValueTask.FromResult(error);
    }
}

// Handlers whose class-level attributes the decorator reads through HandlerMetadata.
internal sealed record GuardedCommand(int Id);

[RequirePermission("tenants", "write")]
internal sealed class RequirePermissionHandler;

[RequireRole("Admin")]
internal sealed class RequireRoleHandler;

[RequirePermission("a", "read")]
[RequirePermission("b", "read")]
internal sealed class RequireBothPermissionsHandler;

[RequireAuthenticated]
internal sealed class RequireAuthenticatedHandler;

[RequireClaim("scope", "read", "write")]
internal sealed class RequireClaimOrHandler;

[RequirePolicy("AtLeast21")]
[RequireRole("Admin")]
internal sealed class PolicyAndRoleHandler;

[RequirePermission("tenants", "write")]
[AllowAnonymous]
internal sealed class AnonymousWinsHandler;

internal sealed class NoAttributesHandler;
