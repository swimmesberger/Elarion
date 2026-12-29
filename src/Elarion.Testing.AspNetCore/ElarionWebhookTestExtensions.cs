using System.Net.Http.Headers;
using System.Text;
using Elarion.Abstractions.Webhooks;
using Elarion.Webhooks;
using Elarion.WebhookSignatures;
using Microsoft.Extensions.DependencyInjection;

namespace Elarion.Testing.AspNetCore;

/// <summary>Sends webhooks to the receivers of a host under test, signed as their sender signs them (spec 0160).</summary>
public static class ElarionWebhookTestExtensions {
    /// <summary>
    /// Sends a webhook to the receiver of <typeparamref name="TWebhook"/>: signed after Standard Webhooks with the secret the host has for it, and
    /// checked by the host like a real one. The handler has not run when this answers; run the queues (<c>host.Queues.RunDueAsync()</c>).
    /// </summary>
    /// <remarks>
    /// Set the secret in the test host's configuration, <c>Elarion:WebhookReceivers:{name}:Secrets</c>. A receiver with a scheme of its own is
    /// called with a request the test signs itself.
    /// </remarks>
    /// <example>
    /// <code>
    /// using var client = factory.CreateClient();
    /// var answer = await client.SendWebhookAsync&lt;PaymentWebhook&gt;(factory.Services, """{"type":"payment.succeeded","data":{"id":"pay_1"}}""");
    /// answer.EnsureSuccessStatusCode();
    /// </code>
    /// </example>
    /// <typeparam name="TWebhook">The record with <see cref="WebhookReceiverAttribute"/>.</typeparam>
    /// <param name="client">A client of the host.</param>
    /// <param name="services">The services of the host.</param>
    /// <param name="body">The body, as the sender writes it.</param>
    /// <param name="id">The id of the webhook, to send one twice; a new one without it.</param>
    /// <param name="account">The account of the sender, for sources that know some.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The answer of the host.</returns>
    public static async Task<HttpResponseMessage> SendWebhookAsync<TWebhook>(this HttpClient client, IServiceProvider services, string body, string? id = null,
        string? account = null, CancellationToken cancellationToken = default) where TWebhook : ReceivedWebhook {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(body);
        var receivers = services.GetService<IWebhookReceivers>()
                        ?? throw new InvalidOperationException(
                            "The host under test receives no webhooks. Reference the package Elarion.WebhookReceivers.AspNetCore in the application (a host on "
                            + "PostgreSQL then registers it), or call AddElarionWebhookReceivers in the host.");
        var receiver = receivers.All.FirstOrDefault(static receiver => receiver.Type == typeof(TWebhook))
                       ?? throw new InvalidOperationException(
                           $"{typeof(TWebhook).Name} is no receiver of the host under test. Mark it with [WebhookReceiver(\"name\")], in a module that is switched on.");
        if (receiver.Scheme is not null)
            throw new InvalidOperationException(
                $"The sender of {typeof(TWebhook).Name} signs in its own way ({receiver.Scheme.GetType().Name}), so the test has to sign the request itself.");

        await using var scope = services.CreateAsyncScope();
        var source = await scope.ServiceProvider.GetRequiredService<IWebhookSources>().FindAsync(receiver.Name, account, cancellationToken);
        if (source is not { Secrets: [var secret, ..] } || StandardWebhooks.KeyOf(secret) is not { } key)
            throw new InvalidOperationException(
                $"The host under test has no secret for the receiver '{receiver.Name}'{(account is null ? "" : $" and the account '{account}'")}. Set "
                + $"'Elarion:WebhookReceivers:{receiver.Name}:Secrets' to one that starts with whsec_.");

        var bytes = Encoding.UTF8.GetBytes(body);
        var now = (services.GetService<TimeProvider>() ?? TimeProvider.System).GetUtcNow();
        using var request = new HttpRequestMessage(HttpMethod.Post,
            $"{receivers.Path}/{receiver.Name}{(account is null ? "" : "/" + Uri.EscapeDataString(account))}");
        request.Content = new ByteArrayContent(bytes) { Headers = { ContentType = new MediaTypeHeaderValue("application/json") } };
        foreach (var (name, value) in StandardWebhooks.Sign(id ?? $"msg_{Guid.CreateVersion7():N}", now, bytes, [key])) request.Headers.Add(name, value);
        return await client.SendAsync(request, cancellationToken);
    }
}
