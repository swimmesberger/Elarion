using System.Diagnostics;
using Elarion.Abstractions.Pipeline;
using Elarion.Abstractions;
using Elarion.Abstractions.Authorization;
using Elarion.Diagnostics;

namespace Elarion.Pipeline;

/// <summary>
/// Enforces the authorization requirements of a handler: those it declares (<c>[RequirePermission]</c>,
/// <c>[RequirePermissionFor]</c>, <c>[RequireRole]</c>, <c>[RequireClaim]</c>, <c>[RequirePolicy]</c>,
/// <c>[RequireResource]</c>, <c>[RequireAuthenticated]</c>), or, when it declares none of the caller requirements, the
/// implicit one: an authenticated caller who holds the permission named like the operation (ADR-0141). The
/// requirements are read off the concrete handler type via <see cref="HandlerMetadata"/> — never <c>inner.GetType()</c>
/// — so the guard is correct at any position in the decorator chain (the generator places it as the outermost
/// functional gate, so denied requests never touch caching, the pipeline, or the handler). A failed requirement
/// short-circuits with <see cref="AppError.Unauthorized(string, string, object)"/> (unauthenticated) or
/// <see cref="AppError.Forbidden(string, string, object)"/>.
/// </summary>
/// <remarks>
/// <para>
/// Who may call guards the call that enters the application (ADR-0245, point 4): the operation permission or the
/// declared caller requirements, the global rules and the permission ceiling are evaluated when a caller reaches the
/// operation. An admitted handler runs as an <see cref="ApplicationCall"/>.
/// </para>
/// <para>
/// Inside an application call the application, not a caller, decided to make the call, so none of that is asked.
/// Only <c>[RequireResource]</c>, which says which record, holds on every call (point 5): the authorizer is given the
/// record rules alone, marked <see cref="AuthorizationRequirements.InProcess"/>, and evaluates them against the user of
/// the scope. A handler without a record rule runs without a call to the authorizer.
/// </para>
/// </remarks>
/// <param name="inner">The next handler in the pipeline.</param>
/// <param name="metadata">The handler's compile-time facts.</param>
/// <param name="authorizer">The authorization decision.</param>
/// <param name="operationPermission">
/// The operation's implicit permission, its name; supplied by the generator when the handler declares no caller
/// requirement, <see langword="null"/> otherwise.
/// </param>
/// <param name="resourceBindings">The typed accessors of the handler's <c>[RequireResource]</c> ids.</param>
/// <param name="memberPermissionBindings">The typed accessors of the handler's <c>[RequirePermissionFor]</c> members.</param>
public sealed class AuthorizationDecorator<TRequest, TResponse>(
    IHandler<TRequest, TResponse> inner,
    HandlerMetadata metadata,
    IAuthorizer authorizer,
    string? operationPermission = null,
    IReadOnlyList<ResourceRequirementBinding<TRequest>>? resourceBindings = null,
    IReadOnlyList<MemberPermissionBinding<TRequest>>? memberPermissionBindings = null
) : IHandler<TRequest, TResponse>
    where TResponse : IResultFailureFactory<TResponse> {
    /// <inheritdoc />
    public ValueTask<TResponse> HandleAsync(TRequest request, CancellationToken ct) {
        // Who may call is asked where a caller enters, never when the application sends the handler in process
        // (ADR-0245, points 4 and 5): inside an application call only the record rules are evaluated, and a handler
        // without one goes straight in, without a call to the authorizer.
        if (ApplicationCall.IsActive)
            return resourceBindings is { Count: > 0 } ? HandleInProcessAsync(request, ct) : inner.HandleAsync(request, ct);

        return HandleCallerAsync(request, ct);
    }

    private async ValueTask<TResponse> HandleCallerAsync(TRequest request, CancellationToken ct) {
        var requirements = HandlerAuthorizationRequirements.Resolve(
            metadata.HandlerType, operationPermission, out var declaredMemberPermissions);

        // Resource ids and member-scoped permissions are per-call state, so they are resolved here from the generated
        // typed accessors (never parsed at run time) and merged into the requirements the authorizer evaluates.
        if (resourceBindings is { Count: > 0 })
            requirements = requirements with { Resources = ResolveResources(request) };

        requirements = MemberPermissionBindings.Apply(
            requirements, declaredMemberPermissions, memberPermissionBindings, request);

        // A handler wired with nothing to decide (the generator never does so): there is no requirement to evaluate.
        if (!requirements.HasAny && !requirements.AllowAnonymous) {
            using var admitted = ApplicationCall.Begin();
            return await inner.HandleAsync(request, ct).ConfigureAwait(false);
        }

        var error = await authorizer.AuthorizeAsync(requirements, request, ct).ConfigureAwait(false);
        if (error is not null) return Deny(error);

        using var call = ApplicationCall.Begin();
        return await inner.HandleAsync(request, ct).ConfigureAwait(false);
    }

    // The record rules of a call the application makes, against the user of the scope: a scope without a user is
    // refused as unauthorized, since the list query's filter would match nothing for it (spec 0086, FR-026, FR-027).
    private async ValueTask<TResponse> HandleInProcessAsync(TRequest request, CancellationToken ct) {
        var requirements = HandlerAuthorizationRequirements.InProcess(metadata.HandlerType, ResolveResources(request));
        var error = await authorizer.AuthorizeAsync(requirements, request, ct).ConfigureAwait(false);
        if (error is not null) return Deny(error);

        return await inner.HandleAsync(request, ct).ConfigureAwait(false);
    }

    private ResourceRequirement[] ResolveResources(TRequest request) {
        var bindings = resourceBindings!;
        var resolved = new ResourceRequirement[bindings.Count];
        for (var i = 0; i < bindings.Count; i++) resolved[i] = bindings[i].Resolve(request);

        return resolved;
    }

    private TResponse Deny(AppError error) {
        // Denials are a security-relevant signal: tag the handler span and count by outcome so 401/403 rates are
        // observable per handler without logging caller identity. The outcome follows the denial's kind — a global rule
        // may answer NotFound — and ErrorKind is a closed enum, so cardinality stays bounded.
        var outcome = HandlerTelemetry.AuthorizationOutcome(error.Kind);
        Activity.Current?.SetTag("elarion.authorization.outcome", outcome);
        HandlerTelemetry.RecordAuthorizationDenied(metadata.HandlerType.Name, outcome);
        return TResponse.Failure(error);
    }
}
