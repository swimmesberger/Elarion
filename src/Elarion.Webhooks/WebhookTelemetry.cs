using System.Diagnostics.Metrics;
using Elarion.Abstractions.Webhooks;

namespace Elarion.Webhooks;

/// <summary>
/// The OpenTelemetry metrics of outgoing webhooks; a host registers <see cref="MeterName"/>. The spans of the calls are those of the queue
/// (<c>Elarion.Queues</c>). Nothing here has a URL or an id of an endpoint.
/// </summary>
public static class WebhookTelemetry {
    /// <summary>The meter name to register with OpenTelemetry metrics.</summary>
    public const string MeterName = "Elarion.Webhooks";

    private static readonly Meter MeterInstance = new(MeterName);

    /// <summary>Counts the deliveries that ended, by how (<c>elarion.webhooks.outcome</c>: <c>delivered</c>, <c>failed</c> or <c>skipped</c>).</summary>
    public static readonly Counter<long> Deliveries = MeterInstance.CreateCounter<long>(
        "elarion.webhooks.deliveries", "{delivery}", "Deliveries of webhook events that ended");

    /// <summary>
    /// Counts the endpoints that were switched off because their server is gone, by the reason (<c>elarion.webhooks.reason</c>: <c>gone</c> or
    /// <c>failing</c>).
    /// </summary>
    public static readonly Counter<long> Disabled = MeterInstance.CreateCounter<long>(
        "elarion.webhooks.endpoints.disabled", "{endpoint}", "Webhook endpoints that were switched off because their server is gone");

    internal static void RecordEnded(WebhookDeliveryState state) {
        if (Deliveries.Enabled)
            Deliveries.Add(1, new KeyValuePair<string, object?>("elarion.webhooks.outcome", state switch {
                WebhookDeliveryState.Delivered => "delivered",
                WebhookDeliveryState.Skipped => "skipped",
                _ => "failed"
            }));
    }

    internal static void RecordDisabled(WebhookDisabledReason reason) {
        Disabled.Add(1, new KeyValuePair<string, object?>("elarion.webhooks.reason", reason == WebhookDisabledReason.Gone ? "gone" : "failing"));
    }
}
