using System.Reflection;
using System.Runtime.CompilerServices;
using Elarion.Abstractions;
using Elarion.Abstractions.Authorization;
using Elarion.Abstractions.Pipeline;
using Elarion.Diagnostics;
using System.Diagnostics;

namespace Elarion.Pipeline;

/// <summary>Applies handler authorization before a stream is accepted.</summary>
public sealed class StreamAuthorizationDecorator<TRequest, TItem>(
    IStreamHandler<TRequest, TItem> inner,
    StreamHandlerMetadata metadata,
    IAuthorizer authorizer,
    bool requireAuthenticatedByDefault = false,
    IReadOnlyList<ResourceRequirementBinding<TRequest>>? resourceBindings = null,
    IReadOnlyList<MemberPermissionBinding<TRequest>>? memberPermissionBindings = null
) : IStreamHandler<TRequest, TItem> {
    /// <inheritdoc />
    public async ValueTask<Result<IAsyncEnumerable<TItem>>> HandleAsync(TRequest request, CancellationToken ct) {
        var type = metadata.HandlerType;
        var allowAnonymous = type.GetCustomAttribute<AllowAnonymousAttribute>(true) is not null;
        var requirements = new AuthorizationRequirements(
            allowAnonymous,
            requireAuthenticatedByDefault,
            type.GetCustomAttributes<RequirePermissionAttribute>(true).Select(x => x.Permission).ToArray(),
            type.GetCustomAttributes<RequireRoleAttribute>(true).Select(x => x.Role).ToArray(),
            type.GetCustomAttributes<RequireClaimAttribute>(true).ToArray(),
            type.GetCustomAttributes<RequirePolicyAttribute>(true).Select(x => x.Policy).ToArray(),
            resourceBindings?.Select(binding => binding.Resolve(request)).ToArray() ?? []) { HandlerType = type };
        requirements = MemberPermissionBindings.Apply(
            requirements, type.GetCustomAttributes<RequirePermissionForAttribute>(true).Count(),
            memberPermissionBindings, request);
        var error = await authorizer.AuthorizeAsync(requirements, request, ct).ConfigureAwait(false);
        if (error is null)
            return await inner.HandleAsync(request, ct).ConfigureAwait(false);

        // The outcome follows the denial's kind (a global rule may answer NotFound); see HandlerTelemetry.
        var outcome = HandlerTelemetry.AuthorizationOutcome(error.Kind);
        Activity.Current?.SetTag("elarion.authorization.outcome", outcome);
        HandlerTelemetry.RecordAuthorizationDenied(metadata.HandlerType.Name, outcome);
        return error;
    }
}
