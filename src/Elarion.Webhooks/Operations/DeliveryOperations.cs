using System.ComponentModel;
using Elarion.Abstractions;
using Elarion.Abstractions.Auditing;
using Elarion.Abstractions.Paging;
using Elarion.Abstractions.Pipeline;
using Elarion.Paging;

namespace Elarion.Webhooks.Operations;

/// <summary>Which deliveries a list takes. Every part is optional, and the parts narrow each other.</summary>
public sealed record WebhookDeliveryFilter {
    /// <summary>The deliveries to one endpoint.</summary>
    [Description("The deliveries to one endpoint, by its id.")]
    public Guid? EndpointId { get; init; }

    /// <summary>The deliveries in one state.</summary>
    [Description("The deliveries in one state: Waiting, Delivered, Failed or Skipped.")]
    public WebhookDeliveryState? State { get; init; }

    /// <summary>The deliveries of one event type.</summary>
    [Description("The deliveries of one event type, by its name.")]
    public string? EventType { get; init; }

    /// <summary>The deliveries of events published at or after this time.</summary>
    [Description("The deliveries of events published at or after this time.")]
    public DateTimeOffset? CreatedFrom { get; init; }

    /// <summary>The deliveries of events published before this time.</summary>
    [Description("The deliveries of events published before this time.")]
    public DateTimeOffset? CreatedBefore { get; init; }
}

/// <summary>Lists the deliveries that match a filter, newest first, a page at a time.</summary>
public sealed record ListWebhookDeliveries : IQuery, IKeysetPageRequest {
    /// <summary>Which deliveries; <see langword="null"/> for every one the caller sees.</summary>
    [Description("Which deliveries; leave it out for all of them.")]
    public WebhookDeliveryFilter? Filter { get; init; }

    /// <inheritdoc />
    [Description("The endCursor of the page before, to read the page after it.")]
    public string? After { get; init; }

    /// <inheritdoc />
    [Description("The startCursor of the page after, to read the page before it.")]
    public string? Before { get; init; }

    /// <summary>How many deliveries a page holds: 20 unless set, at most <see cref="WebhooksModule.MaxPageSize"/>.</summary>
    [Description("How many deliveries a page holds: 20 unless set, at most 100.")]
    public int Size { get; init; } = 20;
}

/// <summary>A page of deliveries, newest first.</summary>
public sealed record WebhookDeliveryPage {
    /// <summary>The deliveries of the page, without the content of their events.</summary>
    public required IReadOnlyList<WebhookDeliverySummary> Items { get; init; }

    /// <summary>The cursor of the page's first delivery: send it as <see cref="ListWebhookDeliveries.Before"/> for the page before.</summary>
    public string? StartCursor { get; init; }

    /// <summary>The cursor of the page's last delivery: send it as <see cref="ListWebhookDeliveries.After"/> for the page after.</summary>
    public string? EndCursor { get; init; }

    /// <summary>Whether older deliveries follow.</summary>
    public bool HasNext { get; init; }

    /// <summary>Whether newer deliveries precede.</summary>
    public bool HasPrevious { get; init; }
}

/// <summary>An event for one endpoint, and what became of it.</summary>
public sealed record WebhookDeliverySummary {
    /// <summary>Its id.</summary>
    public required Guid Id { get; init; }

    /// <summary>The event, which the receiver gets as <c>webhook-id</c>, the same in every attempt and replay.</summary>
    public required Guid EventId { get; init; }

    /// <summary>The endpoint.</summary>
    public required Guid EndpointId { get; init; }

    /// <summary>The name of the event type.</summary>
    public required string EventType { get; init; }

    /// <summary>What became of it.</summary>
    public required WebhookDeliveryState State { get; init; }

    /// <summary>The attempts since it was published or sent again the last time. One the server put off with a <c>429</c> does not count.</summary>
    public required int Attempts { get; init; }

    /// <summary>How often a person sent it again.</summary>
    public required int Replays { get; init; }

    /// <summary>When the event was published.</summary>
    public required DateTimeOffset CreatedAt { get; init; }

    /// <summary>When the last attempt began.</summary>
    public DateTimeOffset? LastAttemptAt { get; init; }

    /// <summary>The status the server answered to it; <see langword="null"/> when there was no answer.</summary>
    public int? LastStatus { get; init; }

    /// <summary>Why there was no answer.</summary>
    public WebhookProblem? LastProblem { get; init; }

    /// <summary>How long the last attempt took, in milliseconds.</summary>
    public int? LastDurationMs { get; init; }

    /// <summary>When the next attempt may begin, while it waits.</summary>
    public DateTimeOffset? NextAttemptAt { get; init; }

    /// <summary>When it arrived the first time.</summary>
    public DateTimeOffset? DeliveredAt { get; init; }

    /// <summary>When it came to its end.</summary>
    public DateTimeOffset? EndedAt { get; init; }

    /// <summary>The trace of the request that published the event.</summary>
    public string? TraceId { get; init; }
}

/// <summary>Lists the deliveries, newest first, a page at a time: the event, the state, the attempts, the last status and the next attempt.</summary>
[Operation(WebhooksModule.ListDeliveries, Transports = WebhooksModule.Transports)]
[Description("Lists the webhook deliveries that match a filter (endpoint, state, event type, time), newest first, a page at a time, with the attempts, the last status and the next attempt.")]
[ProducesError(WebhookErrorCodes.MalformedCursor, ErrorKind.Validation)]
[ProducesError(WebhookErrorCodes.TenantRequired, ErrorKind.BusinessRule)]
internal sealed class ListWebhookDeliveriesHandler(WebhookBrowser webhooks) : IHandler<ListWebhookDeliveries, Result<WebhookDeliveryPage>> {
    /// <inheritdoc />
    public async ValueTask<Result<WebhookDeliveryPage>> HandleAsync(ListWebhookDeliveries query, CancellationToken ct) {
        if (webhooks.TenantMissing() is { } missing) return missing;

        try {
            return await webhooks.ListDeliveriesAsync(query, ct).ConfigureAwait(false);
        }
        catch (MalformedCursorException) {
            return AppError.Validation("The cursor is not one this list answered.", WebhookErrorCodes.MalformedCursor);
        }
    }
}

/// <summary>Reads one delivery.</summary>
public sealed record GetWebhookDelivery : IQuery {
    /// <summary>The delivery's id.</summary>
    [Description("The delivery's id.")]
    public required Guid Id { get; init; }
}

/// <summary>One delivery with what is sent.</summary>
public sealed record WebhookDeliveryDetails {
    /// <summary>The delivery, as the list shows it.</summary>
    public required WebhookDeliverySummary Delivery { get; init; }

    /// <summary>The JSON that is sent; <see langword="null"/> for a caller who does not meet the requirements of the event type.</summary>
    public string? Body { get; init; }

    /// <summary>Whether <see cref="Body"/> is left out because the caller may not read it.</summary>
    public required bool IsBodyHidden { get; init; }
}

/// <summary>
/// Reads one delivery, with the JSON that is sent when the caller meets the requirements of the event type. What the server answered beyond its
/// status is not kept.
/// </summary>
[Operation(WebhooksModule.GetDelivery, Transports = WebhooksModule.Transports)]
[Description("Reads one webhook delivery by its id: the state, the attempts, the last status, and the JSON that is sent when the caller may read events of this type.")]
[ProducesError(WebhookErrorCodes.DeliveryNotFound, ErrorKind.NotFound)]
[ProducesError(WebhookErrorCodes.TenantRequired, ErrorKind.BusinessRule)]
internal sealed class GetWebhookDeliveryHandler(WebhookBrowser webhooks, WebhookCatalog catalog, EndpointAccess access)
    : IHandler<GetWebhookDelivery, Result<WebhookDeliveryDetails>> {
    /// <inheritdoc />
    public async ValueTask<Result<WebhookDeliveryDetails>> HandleAsync(GetWebhookDelivery query, CancellationToken ct) {
        if (webhooks.TenantMissing() is { } missing) return missing;
        if (await webhooks.FindDeliveryAsync(query.Id, ct).ConfigureAwait(false) is not { } delivery) return ReplayRules.NoSuchDelivery(query.Id);

        // Nobody knows who may read an event whose declaration is gone.
        var isVisible = catalog.Find(delivery.EventType) is { } type && await access.AllowsAsync(type, ct).ConfigureAwait(false);
        return new WebhookDeliveryDetails {
            Delivery = delivery, IsBodyHidden = !isVisible, Body = isVisible ? await webhooks.ReadBodyAsync(delivery.EventId, ct).ConfigureAwait(false) : null
        };
    }
}

/// <summary>Sends one delivery again.</summary>
public sealed record ReplayWebhookDelivery : ICommand {
    /// <summary>The delivery's id.</summary>
    [Description("The delivery's id.")]
    public required Guid Id { get; init; }
}

/// <summary>What <c>webhooks.deliveries.replay</c> did.</summary>
public sealed record ReplayedWebhookDelivery {
    /// <summary>Whether it is sent again because of this call. False when it waited already.</summary>
    public required bool WasStarted { get; init; }

    /// <summary>The delivery now.</summary>
    public required WebhookDeliverySummary Delivery { get; init; }
}

/// <summary>
/// Sends one delivery again, also one that arrived: the same event under the same id, with ten attempts of its own. One that waits stays as it
/// is. The record keeps that a delivery arrived, whatever becomes of this. The caller has to meet the requirements of all event types of the
/// endpoint.
/// </summary>
[Operation(WebhooksModule.ReplayDelivery, Transports = WebhooksModule.Transports)]
[Auditable(RequiresTrail = false)]
[Description("Sends one webhook delivery again, also one that arrived: the same event under the same id. One that waits already is not changed.")]
[ProducesError(WebhookErrorCodes.DeliveryNotFound, ErrorKind.NotFound)]
[ProducesError(WebhookErrorCodes.TenantRequired, ErrorKind.BusinessRule)]
[ProducesError(WebhookErrorCodes.EventTypeForbidden, ErrorKind.Forbidden)]
[ProducesError(WebhookErrorCodes.EventTypeGone, ErrorKind.BusinessRule)]
[ProducesError(WebhookErrorCodes.EndpointOff, ErrorKind.BusinessRule)]
internal sealed class ReplayWebhookDeliveryHandler(
    WebhookBrowser webhooks,
    WebhookEndpoints endpoints,
    WebhookRecords records,
    EndpointAccess access,
    IAuditScope audit) : IHandler<ReplayWebhookDelivery, Result<ReplayedWebhookDelivery>> {
    /// <inheritdoc />
    public async ValueTask<Result<ReplayedWebhookDelivery>> HandleAsync(ReplayWebhookDelivery command, CancellationToken ct) {
        audit.SetResourceId(command.Id.ToString());
        if (webhooks.TenantMissing() is { } missing) return missing;
        if (await webhooks.FindDeliveryAsync(command.Id, ct).ConfigureAwait(false) is not { } delivery
            || await endpoints.FindAsync(delivery.EndpointId, ct).ConfigureAwait(false) is not { } endpoint) return ReplayRules.NoSuchDelivery(command.Id);

        audit.AddDetail("endpoint", endpoint.Id.ToString());
        audit.AddDetail("eventType", delivery.EventType);
        if (await access.RequireAllTypesAsync(endpoint.EventTypes, ct).ConfigureAwait(false) is { } refused) return refused;
        if (endpoint.State == WebhookEndpointState.Disabled) return ReplayRules.IsOff();
        if (!endpoint.EventTypes.Contains(delivery.EventType, StringComparer.Ordinal))
            return AppError.BusinessRule($"The endpoint does not get '{delivery.EventType}' any more.", WebhookErrorCodes.EventTypeGone);

        var wasStarted = await records.ReplayAsync(endpoint, command.Id, ct).ConfigureAwait(false);
        audit.AddDetail("started", wasStarted ? "true" : "false");
        return await webhooks.FindDeliveryAsync(command.Id, ct).ConfigureAwait(false) is { } now
            ? new ReplayedWebhookDelivery { WasStarted = wasStarted, Delivery = now }
            : ReplayRules.NoSuchDelivery(command.Id);
    }
}

/// <summary>What both replays refuse.</summary>
internal static class ReplayRules {
    public static AppError NoSuchDelivery(Guid id) {
        return AppError.NotFound($"No webhook delivery has the id {id}.", WebhookErrorCodes.DeliveryNotFound);
    }

    // It would only be skipped again.
    public static AppError IsOff() {
        return AppError.BusinessRule("The endpoint is off. Switch it on first.", WebhookErrorCodes.EndpointOff);
    }
}
