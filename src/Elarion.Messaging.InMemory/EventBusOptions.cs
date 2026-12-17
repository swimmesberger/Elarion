namespace Elarion.Messaging.InMemory;

/// <summary>
/// Configures the in-memory integration-event (Plane B) delivery tier.
/// </summary>
/// <remarks>
/// These options affect only the current process. The in-memory integration-event tier does not
/// persist buffered or in-flight events across restarts; events flushed but not yet delivered when
/// the process exits are lost. Use the EF Core transactional outbox for at-least-once guarantees.
/// </remarks>
public sealed record EventBusOptions {
    /// <summary>
    /// Whether the hosted integration-event delivery pump drains and dispatches flushed events.
    /// </summary>
    /// <remarks>
    /// When disabled, integration events can still be published and buffered, but they are not
    /// delivered until a pump is enabled. Domain-event publishing is unaffected.
    /// </remarks>
    public bool Enabled { get; init; } = true;

    /// <summary>
    /// Maximum number of flushed integration events that may wait for delivery before the
    /// after-commit flush applies back-pressure.
    /// </summary>
    /// <remarks>Values below one are normalized to one by configuration-based registration.</remarks>
    public int DeliveryChannelCapacity { get; init; } = 1024;

    /// <summary>
    /// How long a publish or a commit waits for room in a full delivery channel before the event is dropped with an
    /// Error log naming it.
    /// </summary>
    /// <remarks>
    /// The pump makes room one consumer at a time, so a wait this long means a consumer is stuck; a request must not
    /// hang behind it. <see cref="TimeSpan.Zero"/> never waits; <see cref="Timeout.InfiniteTimeSpan"/> waits as long as
    /// the pump runs. A consumer's own publish never waits (it would wait for itself): it goes to an overflow the pump
    /// drains. Once the host stops, nothing waits.
    /// </remarks>
    public TimeSpan DeliveryChannelWaitTimeout { get; init; } = TimeSpan.FromSeconds(5);
}
