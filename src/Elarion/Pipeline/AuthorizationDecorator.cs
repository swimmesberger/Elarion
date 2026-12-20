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
/// The implicit requirement guards the call that enters the application. An admitted handler runs as an
/// <see cref="ApplicationCall"/>, so a handler it calls in process is checked against its declared requirements only:
/// the application, not the caller, decided to make that call.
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
    public async ValueTask<TResponse> HandleAsync(TRequest request, CancellationToken ct) {
        var requirements = HandlerAuthorizationRequirements.Resolve(
            metadata.HandlerType, operationPermission, out var declaredMemberPermissions);

        // Resource ids and member-scoped permissions are per-call state, so they are resolved here from the generated
        // typed accessors (never parsed at run time) and merged into the requirements the authorizer evaluates.
        if (resourceBindings is { Count: > 0 }) {
            var resolved = new ResourceRequirement[resourceBindings.Count];
            for (var i = 0; i < resourceBindings.Count; i++) resolved[i] = resourceBindings[i].Resolve(request);

            requirements = requirements with { Resources = resolved };
        }

        requirements = MemberPermissionBindings.Apply(
            requirements, declaredMemberPermissions, memberPermissionBindings, request);

        // An in-process call of an operation that declares nothing: the call that entered was authorized (global rules
        // included), so there is nothing left to decide, and the code already runs as the application.
        if (!requirements.HasAny && !requirements.AllowAnonymous) {
            using var inProcess = ApplicationCall.Begin();
            return await inner.HandleAsync(request, ct).ConfigureAwait(false);
        }

        var error = await authorizer.AuthorizeAsync(requirements, request, ct).ConfigureAwait(false);
        if (error is not null) {
            // Denials are a security-relevant signal: tag the handler span and count by outcome so
            // 401/403 rates are observable per handler without logging caller identity. The outcome follows
            // the denial's kind — a global rule may answer NotFound — and ErrorKind is a closed enum, so
            // cardinality stays bounded.
            var outcome = HandlerTelemetry.AuthorizationOutcome(error.Kind);
            Activity.Current?.SetTag("elarion.authorization.outcome", outcome);
            HandlerTelemetry.RecordAuthorizationDenied(metadata.HandlerType.Name, outcome);
            return TResponse.Failure(error);
        }

        using var call = ApplicationCall.Begin();
        return await inner.HandleAsync(request, ct).ConfigureAwait(false);
    }
}
