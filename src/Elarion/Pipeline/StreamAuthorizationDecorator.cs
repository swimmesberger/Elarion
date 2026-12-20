using Elarion.Abstractions;
using Elarion.Abstractions.Authorization;
using Elarion.Abstractions.Pipeline;
using Elarion.Diagnostics;
using System.Diagnostics;

namespace Elarion.Pipeline;

/// <summary>
/// Applies handler authorization before a stream is accepted: the requirements the stream handler declares, or the
/// operation's implicit one (an authenticated caller holding the permission named like it, ADR-0141). A refused caller
/// gets the denial as the start's failure, so no item is produced. An admitted stream runs as an
/// <see cref="ApplicationCall"/>, its start and every step of its sequence, so what it sends in process runs on behalf of
/// the application (ADR-0245, FR-018). Inside an application call, who may call is not asked: only the handler's
/// <c>[RequireResource]</c> is evaluated, marked <see cref="AuthorizationRequirements.InProcess"/>, and a stream handler
/// without one starts without a call to the authorizer, as <see cref="AuthorizationDecorator{TRequest,TResponse}"/> does.
/// </summary>
/// <param name="inner">The next stream handler in the pipeline.</param>
/// <param name="metadata">The stream handler's compile-time facts.</param>
/// <param name="authorizer">The authorization decision.</param>
/// <param name="operationPermission">
/// The operation's implicit permission; supplied by the generator when the handler declares no caller requirement.
/// </param>
/// <param name="resourceBindings">The typed accessors of the handler's <c>[RequireResource]</c> ids.</param>
/// <param name="memberPermissionBindings">The typed accessors of the handler's <c>[RequirePermissionFor]</c> members.</param>
public sealed class StreamAuthorizationDecorator<TRequest, TItem>(
    IStreamHandler<TRequest, TItem> inner,
    StreamHandlerMetadata metadata,
    IAuthorizer authorizer,
    string? operationPermission = null,
    IReadOnlyList<ResourceRequirementBinding<TRequest>>? resourceBindings = null,
    IReadOnlyList<MemberPermissionBinding<TRequest>>? memberPermissionBindings = null
) : IStreamHandler<TRequest, TItem> {
    /// <inheritdoc />
    public async ValueTask<Result<IAsyncEnumerable<TItem>>> HandleAsync(TRequest request, CancellationToken ct) {
        // Who may call is asked where a caller enters, never when the application sends the stream handler in process
        // (ADR-0245, points 4 and 5): inside an application call only its record rules are evaluated.
        var requirements = ApplicationCall.IsActive
            ? HandlerAuthorizationRequirements.InProcess(metadata.HandlerType, ResolveResources(request))
            : CallerRequirements(request);
        if (!requirements.HasAny && !requirements.AllowAnonymous)
            return await ApplicationCallStream.StartAsync(inner, request, ct).ConfigureAwait(false);

        var error = await authorizer.AuthorizeAsync(requirements, request, ct).ConfigureAwait(false);
        if (error is null)
            return await ApplicationCallStream.StartAsync(inner, request, ct).ConfigureAwait(false);

        // The outcome follows the denial's kind (a global rule may answer NotFound); see HandlerTelemetry.
        var outcome = HandlerTelemetry.AuthorizationOutcome(error.Kind);
        Activity.Current?.SetTag("elarion.authorization.outcome", outcome);
        HandlerTelemetry.RecordAuthorizationDenied(metadata.HandlerType.Name, outcome);
        return error;
    }

    private AuthorizationRequirements CallerRequirements(TRequest request) {
        var requirements = HandlerAuthorizationRequirements.Resolve(
            metadata.HandlerType, operationPermission, out var declaredMemberPermissions);
        if (resourceBindings is { Count: > 0 })
            requirements = requirements with { Resources = ResolveResources(request) };

        return MemberPermissionBindings.Apply(
            requirements, declaredMemberPermissions, memberPermissionBindings, request);
    }

    private IReadOnlyList<ResourceRequirement> ResolveResources(TRequest request) {
        if (resourceBindings is not { Count: > 0 }) return [];

        var resolved = new ResourceRequirement[resourceBindings.Count];
        for (var i = 0; i < resourceBindings.Count; i++) resolved[i] = resourceBindings[i].Resolve(request);

        return resolved;
    }
}
