using Elarion.Abstractions;
using Elarion.Abstractions.Authorization;
using Elarion.Abstractions.Pipeline;

namespace Elarion.Pipeline;

/// <summary>
/// Applies handler authorization before a stream is accepted: the requirements the stream handler declares, or the
/// operation's implicit one (an authenticated caller holding the permission named like it, ADR-0141). A refused caller
/// gets the denial as the start's failure, so no item is produced. An admitted stream runs as an
/// <see cref="ApplicationCall"/>, its start and every step of its sequence, so what it sends in process runs on behalf of
/// the application (ADR-0245, FR-018). Inside an application call, who may call is not asked: only the handler's
/// <c>[RequireResource]</c> is evaluated, marked <see cref="AuthorizationRequirements.InProcess"/>, and a stream handler
/// without one starts without a call to the authorizer, as <see cref="AuthorizationDecorator{TRequest,TResponse}"/> does.
/// A decorator built with nothing to decide (no operation permission, no requirement on the handler, no resource rule),
/// which the generator never builds, refuses every caller with <c>forbidden</c> before the stream starts.
/// </summary>
/// <param name="inner">The next stream handler in the pipeline.</param>
/// <param name="metadata">The stream handler's compile-time facts.</param>
/// <param name="authorizer">The authorization decision.</param>
/// <param name="operationPermission">
/// The operation's implicit permission; supplied by the generator when the handler declares no caller requirement.
/// </param>
/// <param name="resourceBindings">The typed accessors of the handler's <c>[RequireResource]</c> ids.</param>
/// <param name="memberPermissionBindings">The typed accessors of the handler's <c>[RequirePermissionFor]</c> members.</param>
/// <param name="checksCaller">
/// Whether the stage checks who may call on every call: <see langword="true"/> in the way in of a stream operation
/// (<see cref="IStreamOperation{TRequest,TItem}"/>, ADR-0246); <see langword="false"/> in the stream handler's pipeline,
/// which checks who may call only outside an application call.
/// </param>
public sealed class StreamAuthorizationDecorator<TRequest, TItem>(
    IStreamHandler<TRequest, TItem> inner,
    StreamHandlerMetadata metadata,
    IAuthorizer authorizer,
    string? operationPermission = null,
    IReadOnlyList<ResourceRequirementBinding<TRequest>>? resourceBindings = null,
    IReadOnlyList<MemberPermissionBinding<TRequest>>? memberPermissionBindings = null,
    bool checksCaller = false
) : IStreamHandler<TRequest, TItem> {
    /// <inheritdoc />
    public async ValueTask<Result<IAsyncEnumerable<TItem>>> HandleAsync(TRequest request, CancellationToken ct) {
        // Who may call is asked where a caller enters, never when the application sends the stream handler in process
        // (ADR-0245, points 4 and 5): inside an application call only its resource rules are evaluated, and a stream
        // handler without one starts without a call to the authorizer.
        // The way in, which a transport resolves, asks who may call wherever it is called from (ADR-0246).
        AuthorizationRequirements requirements;
        if (!checksCaller && ApplicationCall.IsActive) {
            if (resourceBindings is not { Count: > 0 })
                return await ApplicationCallStream.StartAsync(inner, request, ct).ConfigureAwait(false);

            requirements = HandlerAuthorizationRequirements.InProcess(
                metadata.HandlerType, ResourceRequirementBindings.Resolve(resourceBindings, request));
        } else {
            requirements = CallerRequirements(request);

            // Built with nothing to decide (the generator never does so), it refuses rather than admit every caller.
            if (!requirements.HasAny && !requirements.AllowAnonymous)
                return Deny(AuthorizationRefusal.Forbidden(null, AuthorizationRefusal.NothingToDecide));
        }

        var error = await authorizer.AuthorizeAsync(requirements, request, ct).ConfigureAwait(false);
        if (error is null)
            return await ApplicationCallStream.StartAsync(inner, request, ct).ConfigureAwait(false);

        return Deny(error);
    }

    private AuthorizationRequirements CallerRequirements(TRequest request) {
        var requirements = HandlerAuthorizationRequirements.Resolve(
            metadata.HandlerType, operationPermission, out var declaredMemberPermissions);
        if (resourceBindings is { Count: > 0 })
            requirements = requirements with { Resources = ResourceRequirementBindings.Resolve(resourceBindings, request) };

        return MemberPermissionBindings.Apply(
            requirements, declaredMemberPermissions, memberPermissionBindings, request);
    }

    private Result<IAsyncEnumerable<TItem>> Deny(AppError error) {
        AuthorizationRefusal.Record(metadata.HandlerType, error.Kind);
        return error;
    }
}
