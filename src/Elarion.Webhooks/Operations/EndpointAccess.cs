using Elarion.Abstractions;
using Elarion.Abstractions.Authorization;
using Elarion.Abstractions.Hosting;
using Elarion.Abstractions.Webhooks;
using Microsoft.Extensions.DependencyInjection;

namespace Elarion.Webhooks.Operations;

/// <summary>
/// Whether the caller may let an endpoint get its events: the requirements on the declaration of each (FR-009, FR-036). They are asked in the
/// same way as those of a client event somebody subscribes to.
/// </summary>
/// <remarks>Without an authorizer an event that requires something is refused.</remarks>
[UsesCapability(ElarionCapability.Webhooks)]
internal sealed class EndpointAccess(WebhookCatalog catalog, IServiceProvider services) {
    /// <summary>Whether the caller meets the requirements of the event type.</summary>
    public async ValueTask<bool> AllowsAsync(WebhookEventType type, CancellationToken ct) {
        if (!type.Requirements.HasAny) return true;

        return services.GetService<IAuthorizer>() is { } authorizer
               && await authorizer.AuthorizeAsync(type.Requirements, null, ct).ConfigureAwait(false) is null;
    }

    /// <summary>Refuses a caller who does not meet the requirements of every one of the types.</summary>
    /// <param name="types">The types the endpoint has, and the ones it gets.</param>
    /// <param name="ct">Cancels the question.</param>
    /// <param name="mayBeGone">
    /// Whether a type that is not offered any more is passed over: a change may take it off, and refuses it when it is among the new ones.
    /// </param>
    public async ValueTask<AppError?> RequireAllTypesAsync(IEnumerable<string> types, CancellationToken ct, bool mayBeGone = false) {
        foreach (var name in types.Distinct(StringComparer.Ordinal))
            if (catalog.Find(name) is not { } type) {
                if (!mayBeGone)
                    return AppError.BusinessRule($"The application does not send '{name}' any more. Take it off the endpoint first.",
                        WebhookErrorCodes.EventTypeGone);
            }
            else if (!await AllowsAsync(type, ct).ConfigureAwait(false))
                return AppError.Forbidden($"The event type '{name}' needs a permission you do not have.", WebhookErrorCodes.EventTypeForbidden);

        return null;
    }
}
