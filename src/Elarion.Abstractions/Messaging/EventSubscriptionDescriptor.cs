namespace Elarion.Abstractions.Messaging;

/// <summary>
/// Invokes a generated fan-out subscriber delegate without runtime reflection.
/// </summary>
/// <remarks>
/// The source generator emits delegates of this shape so the runtime can invoke consumer methods
/// without reflection or dynamic dispatch. The consumer is resolved from
/// <paramref name="serviceProvider"/>, which is the dispatch scope's provider.
/// </remarks>
public delegate ValueTask EventSubscriberInvokeDelegate(
    IServiceProvider serviceProvider,
    object @event,
    IEventContext context,
    CancellationToken ct);

/// <summary>Resolves the coarse role that must execute one durable consumer delivery.</summary>
/// <remarks>
/// A <see langword="null"/> result means any node may run the delivery. The resolver runs
/// while publishing, in the publisher's dependency-injection scope, and must not perform remote I/O.
/// </remarks>
public delegate string? EventDeliveryRoleResolver(IServiceProvider serviceProvider, object @event);

/// <summary>
/// Immutable source-generated metadata and invocation logic for one event consumer (a fan-out subscriber).
/// </summary>
/// <remarks>
/// Application code normally does not construct descriptors directly; they are emitted by the event
/// consumer source generator. Manual descriptors are useful in tests or advanced host wiring. Every
/// consumer is a fan-out subscriber — the event bus is pub/sub-only (see ADR-0010); request/reply is served
/// by typed dispatch (<c>IHandlerSender</c>/<c>IHandler</c>) or the named <c>OperationDispatcher</c>.
/// </remarks>
public sealed record EventSubscriptionDescriptor {
    /// <summary>
    /// Identity of this consumer among the composed ones: its class, its method and the event.
    /// </summary>
    public string ConsumerId { get; init; } = string.Empty;

    /// <summary>
    /// The name the job store keeps the deliveries of an integration event to this consumer under
    /// (<see cref="ConsumeEventAttribute.Name"/>); empty for a consumer of domain events.
    /// </summary>
    public string Name { get; init; } = string.Empty;

    /// <summary>The names the consumer had before; a stored delivery under one of them runs with it.</summary>
    public IReadOnlyList<string> Aliases { get; init; } = [];

    /// <summary>The message type this consumer handles (the dispatch address).</summary>
    public required Type EventType { get; init; }

    /// <summary>The dispatch plane this consumer participates in.</summary>
    public required EventPlane Plane { get; init; }

    /// <summary>
    /// The type the consumer is resolved by: the <c>[Service]</c> class that declares the method, or the handler interface
    /// of a consumer that is a handler.
    /// </summary>
    public required Type ServiceType { get; init; }

    /// <summary>The class that declares the consumer; <see langword="null"/> in a descriptor written by hand.</summary>
    public Type? ConsumerType { get; init; }

    /// <summary>
    /// Whether the consumer runs in a transaction of its own, which marks a stored delivery done when it commits: a handler
    /// of an integration event without <c>[NoTransaction]</c>. The end of any other delivery is written after the consumer
    /// returned, so it may run again.
    /// </summary>
    public bool RunsInTransaction { get; init; }

    /// <summary>Ascending invocation order among the consumers of a domain event.</summary>
    public int Order { get; init; }

    /// <summary>
    /// The owning module name used for configuration gating, or <c>null</c> when the consumer
    /// belongs to no module (mapped ungated).
    /// </summary>
    public string? Module { get; init; }

    /// <summary>
    /// Optional role-affinity resolver for durable delivery. It selects where this consumer executes;
    /// it does not affect in-memory event dispatch.
    /// </summary>
    public EventDeliveryRoleResolver? ResolveDeliveryRole { get; init; }

    /// <summary>The fan-out subscriber delegate.</summary>
    public EventSubscriberInvokeDelegate? InvokeAsync { get; init; }
}
