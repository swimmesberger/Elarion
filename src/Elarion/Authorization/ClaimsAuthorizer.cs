using System.Globalization;
using Elarion.Abstractions;
using Elarion.Abstractions.Authorization;
using Elarion.Abstractions.Identity;
using Microsoft.Extensions.Logging;

namespace Elarion.Authorization;

/// <summary>
/// The default, transport-neutral <see cref="IAuthorizer"/>. Evaluates every requirement against
/// <see cref="ICurrentUser"/> (claims and roles), the registered <see cref="IGlobalAuthorizationRule"/>
/// instances, and the registered <see cref="IAuthorizationPolicy"/> instances — no <c>HttpContext</c>, no
/// ASP.NET <c>IAuthorizationService</c> — so the same handler authorization works identically under JSON-RPC,
/// MCP, and HTTP.
/// </summary>
/// <remarks>
/// The concrete type is registered alongside the <see cref="IAuthorizer"/> service, so a host can wrap it:
/// register a decorating <see cref="IAuthorizer"/> that injects <see cref="ClaimsAuthorizer"/> as its inner
/// authorizer. Both registrations use <c>TryAdd</c>, so a host registration that runs <b>before</b>
/// <c>AddElarionAuthorization()</c> wins and no <c>RemoveAll</c> is needed.
/// </remarks>
/// <param name="user">The current principal, whose claims and roles the requirements are evaluated against.</param>
/// <param name="policies">The registered named policies, matched by the name <c>[RequirePolicy]</c> declares.</param>
/// <param name="resourceAuthorizer">The per-resource point-check seam used by <c>[RequireResource]</c>.</param>
/// <param name="options">Claim-type configuration (the permission claim type, the default policy, and so on).</param>
/// <param name="logger">Records denials, including the fail-closed paths.</param>
/// <param name="globalRules">
/// Cross-cutting rules evaluated in registration order after the authenticated gate and before the declared
/// requirements, for a caller only: requirements marked <see cref="AuthorizationRequirements.InProcess"/> run none.
/// Optional: a host that registers none gets the previous behavior exactly.
/// </param>
/// <param name="permissions">
/// The permission decision every <c>[RequirePermission]</c> and <c>[RequirePermissionFor]</c> is evaluated through, shared with handler code and
/// <c>[VisibleWith]</c> members so the three cannot disagree. Optional: without it the authorizer answers from the
/// <see cref="AuthorizationOptions.PermissionClaimType"/> claims itself, exactly as <see cref="ClaimsPermissionChecker"/>
/// does. Either way the caller's <see cref="PermissionCeiling"/> cuts it.
/// </param>
/// <param name="grants">
/// The host's grants, sets expanded, which a permission ceiling that names a set reads. Optional: without them the
/// options answer, which expand no set.
/// </param>
public sealed class ClaimsAuthorizer(
    ICurrentUser user,
    IEnumerable<NamedAuthorizationPolicy> policies,
    IResourceAuthorizer resourceAuthorizer,
    AuthorizationOptions options,
    ILogger<ClaimsAuthorizer> logger,
    IEnumerable<IGlobalAuthorizationRule>? globalRules = null,
    IPermissionChecker? permissions = null,
    IPermissionGrants? grants = null
) : IAuthorizer {
    // Cut to the caller's permission ceiling whichever checker was given (ADR-0237); the registered one already is.
    private readonly IPermissionChecker _permissions = CeilingPermissionChecker.Over(
        permissions ?? new ClaimsPermissionChecker(user, grants ?? options), user, grants ?? options);

    /// <inheritdoc />
    public async ValueTask<AppError?> AuthorizeAsync(
        AuthorizationRequirements requirements, object? resource, CancellationToken ct) {
        // [AllowAnonymous] opts the operation out of authorization entirely, global rules included: a rule must
        // not resurrect a gate the handler deliberately declined.
        if (requirements.AllowAnonymous) return null;

        // Unauthenticated callers fail with 401 before any rule/permission/role/claim/policy check.
        if (requirements.HasAny && !user.IsAuthenticated) return AppError.Unauthorized(options.UnauthorizedMessage);

        // The global rules concern a caller, so a call the application makes in process runs none (ADR-0245).
        if (globalRules is not null && !requirements.InProcess) {
            // DI always supplies a (usually empty) enumerable, and this runs for every authorized invocation:
            // build the context on the first rule so a host with no rules allocates nothing.
            AuthorizationContext? context = null;
            foreach (var rule in globalRules) {
                context ??= new AuthorizationContext(user, resource, requirements.HandlerType);
                var error = await rule.EvaluateAsync(context, ct).ConfigureAwait(false);
                if (error is null) continue;

                // The rule owns the outcome kind and message (it may deliberately answer NotFound to avoid
                // disclosing a resource), so the error is surfaced verbatim rather than reshaped to Forbidden.
                logger.LogDebug(
                    "Authorization denied by global rule '{Rule}' with {ErrorKind}.",
                    rule.GetType().Name,
                    error.Kind);
                return error;
            }
        }

        if (CheckDeclared(requirements) is { } declared) return declared;

        // A caller cut to a permission ceiling passes only an operation a permission admits (ADR-0237): an operation
        // guarded by authentication, a role, a claim, a policy or a resource alone cannot be cut to the ceiling. The
        // ceiling cuts a caller, so a call the application makes in process is not cut (ADR-0245). The gate leaves this
        // to here, because it does not see the member permissions.
        if (requirements.Permissions.Count == 0 && requirements.MemberPermissions.Count == 0
                                                 && !requirements.InProcess && PermissionCeiling.Applies(user))
            return Forbidden("permission ceiling", requirements.HandlerType?.Name ?? "operation");

        // Member-scoped permissions read the request, so they are not part of the payload-independent gate.
        foreach (var memberPermission in requirements.MemberPermissions)
            if (!HoldsAny(memberPermission.Permission, memberPermission.AnyOf))
                return Forbidden("member permission", memberPermission.Permission ?? memberPermission.Member);

        foreach (var policyName in requirements.Policies) {
            var policy = FindPolicy(policyName);
            if (policy is null) {
                // Fail closed: an unregistered policy name denies rather than silently passing.
                logger.LogWarning(
                    "No authorization policy named '{Policy}' is registered; denying the request.", policyName);
                return Forbidden("policy", policyName);
            }

            if (!await policy.EvaluateAsync(new AuthorizationContext(user, resource, requirements.HandlerType), ct)
                    .ConfigureAwait(false))
                return Forbidden("policy", policyName);
        }

        foreach (var resourceRequirement in requirements.Resources) {
            var context = new ResourceAuthorizationContext(
                user,
                resourceRequirement.ResourceType,
                resourceRequirement.ResourceTypeName,
                resourceRequirement.Operation,
                resourceRequirement.ResourceId);
            if (await resourceAuthorizer.AuthorizeResourceAsync(context, ct).ConfigureAwait(false)) continue;

            if (resourceRequirement.DenyAs != ResourceDenial.NotFound)
                return Forbidden("resource", resourceRequirement.ResourceTypeName);

            // A hidden record answers like a missing one, so the caller cannot probe which ids exist.
            logger.LogDebug(
                "Authorization denied: unmet resource requirement '{Requirement}', answered as not found.",
                resourceRequirement.ResourceTypeName);
            return AppError.NotFound(options.ResourceNotFoundMessage);
        }

        return null;
    }

    /// <inheritdoc />
    public ValueTask<AppError?> AuthorizeGateAsync(AuthorizationRequirements requirements, CancellationToken ct) {
        if (requirements.AllowAnonymous) return ValueTask.FromResult<AppError?>(null);

        if (requirements.HasAny && !user.IsAuthenticated)
            return ValueTask.FromResult<AppError?>(AppError.Unauthorized(options.UnauthorizedMessage));

        return ValueTask.FromResult(CheckDeclared(requirements));
    }

    // The payload-independent declared requirements, shared by the full evaluation and the gate so the two cannot
    // drift apart.
    private AppError? CheckDeclared(AuthorizationRequirements requirements) {
        foreach (var permission in requirements.Permissions)
            if (!HoldsAny(permission.Permission, permission.AnyOf))
                return Forbidden("permission", string.Join(" or ", permission.Permissions));

        foreach (var role in requirements.Roles)
            if (!user.IsInRole(role))
                return Forbidden("role", role);

        foreach (var claim in requirements.Claims)
            if (!SatisfiesClaim(claim))
                return Forbidden("claim", claim.ClaimType);

        return null;
    }

    // The permission or any one of the alternatives; a member-scoped requirement naming no permission (a null member, an
    // undeclared value, a missing binding) without alternatives denies.
    private bool HoldsAny(string? permission, IReadOnlyList<string> alternatives) {
        if (permission is not null && _permissions.Holds(permission)) return true;

        foreach (var alternative in alternatives)
            if (_permissions.Holds(alternative))
                return true;

        return false;
    }

    private IAuthorizationPolicy? FindPolicy(string name) {
        foreach (var named in policies)
            if (string.Equals(named.Name, name, StringComparison.Ordinal))
                return named.Policy;

        return null;
    }

    private bool SatisfiesClaim(RequireClaimAttribute claim) {
        var values = user.GetClaimValues(claim.ClaimType);
        return claim.AllowedValues.Count == 0
            ? values.Any()
            : values.Any(value => claim.AllowedValues.Contains(value, StringComparer.Ordinal));
    }

    private AppError Forbidden(string requirementKind, string requirement) {
        // The wire message defaults to a generic "Access denied." so a forbidden caller never learns the
        // permission vocabulary; the unmet requirement stays available to operators through this log.
        logger.LogDebug(
            "Authorization denied: unmet {RequirementKind} requirement '{Requirement}'.",
            requirementKind,
            requirement);
        return AppError.Forbidden(string.Format(CultureInfo.InvariantCulture, options.ForbiddenMessageFormat,
            requirement));
    }
}
