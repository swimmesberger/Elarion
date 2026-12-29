using Elarion.AspNetCore;
using Elarion.Webhooks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace Elarion.WebhookReceivers.AspNetCore;

/// <summary>
/// Maps the URLs of the receivers with <c>app.MapElarion()</c>, two for each name: with an account and without. A URL of no receiver is no
/// route, so it is answered <c>404</c>.
/// </summary>
internal sealed class WebhookReceiverRoutes(IWebhookReceivers receivers) : IElarionEndpointContributor {
    /// <inheritdoc />
    public void Map(IEndpointRouteBuilder endpoints) {
        ArgumentNullException.ThrowIfNull(endpoints);
        if (receivers.All.Count == 0) return;

        // A sender has no sign-in and no cookie: its signature is what is checked.
        var group = endpoints.MapGroup(receivers.Path);
        group.AllowAnonymous().DisableAntiforgery().DisableElarionCrossOriginProtection().ExcludeFromDescription();
        foreach (var receiver in receivers.All) {
            RequestDelegate handle = ActivatorUtilities.CreateInstance<WebhookReceiverEndpoint>(endpoints.ServiceProvider, receiver).HandleAsync;
            foreach (var name in receiver.Aliases.Prepend(receiver.Name).Distinct(StringComparer.Ordinal)) {
                group.MapPost($"/{name}", handle);
                group.MapPost($"/{name}/{{{WebhookReceiverEndpoint.AccountParameter}}}", handle);
            }
        }
    }
}
