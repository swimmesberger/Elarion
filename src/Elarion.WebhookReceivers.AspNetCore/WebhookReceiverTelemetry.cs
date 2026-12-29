using System.Diagnostics.Metrics;
using Elarion.Abstractions.Webhooks;

namespace Elarion.WebhookReceivers.AspNetCore;

/// <summary>
/// The OpenTelemetry metrics of incoming webhooks (spec 0160, FR-016); a host registers <see cref="MeterName"/>. The call is a span of ASP.NET
/// Core, and the work of the handler one of the queue (<c>Elarion.Queues</c>), linked to it.
/// </summary>
public static class WebhookReceiverTelemetry {
    /// <summary>The meter name to register with OpenTelemetry metrics.</summary>
    public const string MeterName = "Elarion.WebhookReceivers";

    private static readonly Meter MeterInstance = new(MeterName);

    /// <summary>
    /// Counts the calls of the receivers by <c>elarion.webhook_receivers.receiver</c> and <c>elarion.webhook_receivers.outcome</c>:
    /// <c>stored</c>; <c>repeated</c>, for one that was stored before; <c>refused</c>, with the reason in <c>elarion.webhook_receivers.reason</c>;
    /// and <c>failed</c>, for one that could not be stored and that the sender has to repeat.
    /// </summary>
    public static readonly Counter<long> Calls = MeterInstance.CreateCounter<long>(
        "elarion.webhook_receivers.calls", "{call}", "Calls of the webhook receivers");

    internal static void Record(string receiver, string outcome, WebhookRefusal? reason = null) {
        if (!Calls.Enabled) return;

        var name = new KeyValuePair<string, object?>("elarion.webhook_receivers.receiver", receiver);
        var ending = new KeyValuePair<string, object?>("elarion.webhook_receivers.outcome", outcome);
        if (reason is { } refusal) Calls.Add(1, name, ending, new KeyValuePair<string, object?>("elarion.webhook_receivers.reason", TextOf(refusal)));
        else Calls.Add(1, name, ending);
    }

    private static string TextOf(WebhookRefusal reason) {
        return reason switch {
            WebhookRefusal.Headers => "headers",
            WebhookRefusal.Time => "time",
            WebhookRefusal.Signature => "signature",
            WebhookRefusal.Account => "account",
            WebhookRefusal.Size => "size",
            WebhookRefusal.Encoding => "encoding",
            _ => "scheme"
        };
    }
}
