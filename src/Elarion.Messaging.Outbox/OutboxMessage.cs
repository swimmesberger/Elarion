using Elarion.Sql;

namespace Elarion.Messaging.Outbox;

/// <summary>
/// One persisted integration-event delivery group awaiting after-commit execution: a row of the
/// <c>elarion_outbox_messages</c> table the package's migration stream creates (ADR-0145).
/// </summary>
/// <remarks>
/// Consumers resolving to the same target role share one row and one retry boundary. The common
/// unbound case therefore remains one row per publish regardless of consumer count. A publish that
/// resolves consumers to several roles writes one envelope per distinct role, all sharing
/// <see cref="MessageId"/> as their inbox/idempotency identity.
/// </remarks>
[SqlRecord("elarion_outbox_messages")]
internal sealed partial record OutboxMessage {
    /// <summary>The unique delivery-group identifier (primary key and lease/finalize identity).</summary>
    [SqlKey]
    public required Guid Id { get; init; }

    /// <summary>
    /// The logical published-message identifier, shared by every target group produced by one publish.
    /// This is the stable <c>IEventContext.MessageId</c> and inbox deduplication key.
    /// </summary>
    public required Guid MessageId { get; init; }

    /// <summary>When the event was published, in UTC.</summary>
    public required DateTimeOffset OccurredOnUtc { get; init; }

    /// <summary>
    /// The published event's <see cref="Type.FullName"/>, used to resolve the CLR type and its consumers at delivery.
    /// </summary>
    public required string EventType { get; init; }

    /// <summary>The JSON-serialized event payload.</summary>
    public required string Payload { get; init; }

    /// <summary>Correlation identifier flowed to consumers via <see cref="Elarion.Abstractions.Messaging.IEventContext.CorrelationId"/>.</summary>
    public required Guid CorrelationId { get; init; }

    /// <summary>
    /// The publisher's W3C <c>traceparent</c> captured at publish time, or <c>null</c> when no trace was active.
    /// Delivery parents its consume span on it so the after-commit consumers stay in the publishing operation's trace.
    /// </summary>
    public string? TraceParent { get; init; }

    /// <summary>
    /// Fixed JSON array of stable consumer identities, in invocation order, for role-routed publishes.
    /// <see langword="null"/> means no consumer for <see cref="EventType"/> declares role routing, so this
    /// envelope targets the catalog's complete ordered consumer array without per-consumer metadata.
    /// </summary>
    [SqlColumn("consumer_ids")]
    public string? ConsumerIdsJson { get; init; }

    /// <summary>
    /// The role that must execute this group, or <see langword="null"/> when any worker may claim it.
    /// </summary>
    public string? TargetRole { get; init; }

    /// <summary>The number of failed delivery attempts made so far.</summary>
    public int Attempts { get; init; }

    /// <summary>When this delivery group completed, or <see langword="null"/> while pending.</summary>
    public DateTimeOffset? ProcessedOnUtc { get; init; }

    /// <summary>The current worker lease token.</summary>
    public Guid? LockId { get; init; }

    /// <summary>Lease expiry or retry visibility deadline.</summary>
    public DateTimeOffset? LockedUntilUtc { get; init; }

    /// <summary>The latest delivery error, retained for diagnostics.</summary>
    public string? Error { get; init; }

    /// <summary>
    /// The tenant the event was published in, or <see langword="null"/> outside a tenant or in the system scope: the
    /// consumers run in that tenant's scope (ADR-0190).
    /// </summary>
    public string? TenantId { get; init; }
}
