using Elarion.Abstractions.MultiTenancy;
using Elarion.Abstractions.Queues;
using Elarion.Abstractions.Webhooks;
using Elarion.Webhooks;
using Elarion.WebhookSignatures;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Elarion.WebhookReceivers.AspNetCore;

/// <summary>Refuses the start of a host whose receivers could take nothing, or anything (spec 0160, FR-004).</summary>
internal sealed class WebhookReceiverStart(IServiceProvider services) : IHostedService {
    /// <inheritdoc />
    public async Task StartAsync(CancellationToken cancellationToken) {
        var receivers = services.GetRequiredService<IWebhookReceivers>().All;
        if (receivers.Count == 0) return;

        var queues = services.GetServices<QueueHandlerDescriptor>()
            .Concat(services.GetServices<IQueueHandlerSource>().SelectMany(static source => source.Handlers))
            .Select(static queue => queue.Name).ToHashSet(StringComparer.Ordinal);
        foreach (var receiver in receivers)
            if (!queues.Contains(WebhookReceiverAttribute.QueuePrefix + receiver.Name))
                throw new InvalidOperationException(
                    $"The webhook receiver '{receiver.Name}' has no handler, so nobody would work on what it takes. Write a class with IHandler<{receiver.Type.Name}>.");

        await using var scope = services.CreateAsyncScope();
        // The application's own sources are asked at each call.
        if (scope.ServiceProvider.GetRequiredService<IWebhookSources>() is not ConfiguredWebhookSources configured) return;

        if (services.GetService<IStoreLoop>() is not null)
            throw new InvalidOperationException(
                $"The webhook receiver '{receivers[0].Name}' has no tenant to store its webhooks in: this host has a store per tenant, and the secrets of the "
                + "configuration name none. Register an IWebhookSources that answers the tenant of an account.");
        foreach (var receiver in receivers) {
            var secrets = configured.SecretsOf(receiver.Name);
            if (secrets.Count == 0)
                throw new InvalidOperationException(
                    $"The webhook receiver '{receiver.Name}' has no secret, so it cannot tell its sender from anybody else. Set "
                    + $"'{ConfiguredWebhookSources.KeyOf(receiver.Name)}' to the secret the sender shows, or register an IWebhookSources.");
            if (receiver.Scheme is null && secrets.Any(static secret => StandardWebhooks.KeyOf(secret) is null))
                throw new InvalidOperationException(
                    $"A secret in '{ConfiguredWebhookSources.KeyOf(receiver.Name)}' is none of Standard Webhooks, which are 'whsec_' and the base64 of at least "
                    + $"{StandardWebhooks.MinKeyBytes} bytes. A sender that signs in another way needs a scheme: [WebhookReceiver(…, Scheme = typeof(…))].");
        }
    }

    /// <inheritdoc />
    public Task StopAsync(CancellationToken cancellationToken) {
        return Task.CompletedTask;
    }
}
