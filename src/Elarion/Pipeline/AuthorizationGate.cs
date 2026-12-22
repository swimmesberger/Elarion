using System.Diagnostics;
using Elarion.Abstractions;
using Elarion.Abstractions.Authorization;
using Elarion.Abstractions.Dispatch;
using Elarion.Abstractions.Pipeline;
using Elarion.Diagnostics;
using Microsoft.Extensions.DependencyInjection;

namespace Elarion.Pipeline;

/// <summary>
/// The <see cref="IOperationGate"/> of a handler with an authorization decorator: evaluates the request-independent
/// part of the same requirements (authentication, permissions — the operation's implicit one included —, roles,
/// claims) through <see cref="IAuthorizer.AuthorizeGateAsync"/>, so a transport that cannot bind the payload still
/// answers an unauthenticated or forbidden caller with the authorization error. A denial is counted and tagged exactly
/// like the decorator's, because a request that fails to bind never reaches the decorator.
/// </summary>
/// <param name="metadata">The handler's compile-time facts, supplied by the generated registration.</param>
/// <param name="operationPermission">
/// The operation's implicit permission when the handler declares no caller requirement (ADR-0141).
/// </param>
public sealed class AuthorizationGate(HandlerMetadata metadata, string? operationPermission = null)
    : IOperationGate {
    /// <inheritdoc />
    public async ValueTask<AppError?> EvaluateAsync(IServiceProvider scope, CancellationToken ct) {
        var requirements = HandlerAuthorizationRequirements.Resolve(metadata, operationPermission);
        if (!requirements.HasAny && !requirements.AllowAnonymous) return null;

        var error = await scope.GetRequiredService<IAuthorizer>().AuthorizeGateAsync(requirements, ct)
            .ConfigureAwait(false);
        if (error is null) return null;

        var outcome = HandlerTelemetry.AuthorizationOutcome(error.Kind);
        Activity.Current?.SetTag("elarion.authorization.outcome", outcome);
        HandlerTelemetry.RecordAuthorizationDenied(metadata.HandlerType.Name, outcome);
        return error;
    }
}
