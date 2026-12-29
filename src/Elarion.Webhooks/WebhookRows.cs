using Elarion.Abstractions.Protection;
using Elarion.Abstractions.Webhooks;
using Elarion.Sql;

// The event types of an endpoint are a text[] column, a type only PostgreSQL has.
[assembly: UseElarionSql(Provider = SqlProvider.Npgsql)]

namespace Elarion.Webhooks;

/// <summary>An endpoint in <c>elarion_webhook_endpoints</c>: where a customer wants which events.</summary>
[SqlRecord("elarion_webhook_endpoints")]
internal sealed partial record WebhookEndpointRow {
    [SqlKey] public required Guid Id { get; init; }

    public string? TenantId { get; init; }

    public required string Url { get; init; }

    public required string Description { get; init; }

    public required IReadOnlyList<string> EventTypes { get; init; }

    public required ProtectedValue Secret { get; init; }

    /// <summary>The secret before the last change, which signs as well until <see cref="PreviousUntil"/>.</summary>
    public ProtectedValue? PreviousSecret { get; init; }

    public DateTimeOffset? PreviousUntil { get; init; }

    public required WebhookEndpointState State { get; init; }

    /// <summary>Why it is off; null while it is on.</summary>
    public WebhookDisabledReason? StateReason { get; init; }

    public required DateTimeOffset StateAt { get; init; }

    /// <summary>The first failure since the last success, unless two days without one lay between two failures.</summary>
    public DateTimeOffset? FailingSince { get; init; }

    public DateTimeOffset? LastFailureAt { get; init; }

    /// <summary>How many calls in a row found the server away, which is what a rest gets longer by.</summary>
    public required int Failures { get; init; }

    public DateTimeOffset? LastSuccessAt { get; init; }

    public required DateTimeOffset CreatedAt { get; init; }

    public required int Version { get; init; }
}

/// <summary>An event in <c>elarion_webhook_events</c>. The body is sent as it is stored, and never read into a type again.</summary>
[SqlRecord("elarion_webhook_events")]
internal sealed partial record WebhookEventRow {
    [SqlKey] public required Guid Id { get; init; }

    public string? TenantId { get; init; }

    public required string Type { get; init; }

    public required string Body { get; init; }

    public string? TraceId { get; init; }

    public required DateTimeOffset CreatedAt { get; init; }
}

/// <summary>An event for one endpoint, in <c>elarion_webhook_deliveries</c>. Its message in the queue has the same id.</summary>
[SqlRecord("elarion_webhook_deliveries")]
internal sealed partial record WebhookDeliveryRow {
    [SqlKey] public required Guid Id { get; init; }

    public required Guid EventId { get; init; }

    public required Guid EndpointId { get; init; }

    public string? TenantId { get; init; }

    public required WebhookDeliveryState State { get; init; }

    /// <summary>The attempts that were used up. One the server put off with a <c>429</c> is not counted.</summary>
    public required int Attempts { get; init; }

    public DateTimeOffset? LastAttemptAt { get; init; }

    public int? LastStatus { get; init; }

    public WebhookProblem? LastProblem { get; init; }

    public int? LastDurationMs { get; init; }

    public DateTimeOffset? DeliveredAt { get; init; }

    public required int Replays { get; init; }

    public required DateTimeOffset CreatedAt { get; init; }

    public DateTimeOffset? EndedAt { get; init; }
}

/// <summary>An endpoint that gets an event.</summary>
[SqlRecord]
internal sealed partial record WebhookReceiverRow {
    public required Guid Id { get; init; }

    public required WebhookEndpointState State { get; init; }
}

/// <summary>All a run needs: the delivery, its event and its endpoint.</summary>
[SqlRecord]
internal sealed partial record WebhookDueRow {
    public required Guid EndpointId { get; init; }

    public required WebhookDeliveryState State { get; init; }

    public required Guid EventId { get; init; }

    public required string EventType { get; init; }

    public required string Body { get; init; }

    public required DateTimeOffset PublishedAt { get; init; }

    public required string Url { get; init; }

    public required ProtectedValue Secret { get; init; }

    public ProtectedValue? PreviousSecret { get; init; }

    public DateTimeOffset? PreviousUntil { get; init; }

    public required int Failures { get; init; }

    /// <summary>Whether the endpoint is on and still has the event type.</summary>
    public required bool IsWanted { get; init; }
}

/// <summary>What a failure changed of an endpoint.</summary>
[SqlRecord]
internal sealed partial record WebhookFailingRow {
    public required DateTimeOffset FailingSince { get; init; }

    public required string Url { get; init; }
}
