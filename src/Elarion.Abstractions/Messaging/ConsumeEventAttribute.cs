using Elarion.Abstractions.Results;

namespace Elarion.Abstractions.Messaging;

/// <summary>
/// Marks an event consumer, discovered by the event consumer source generator and registered as
/// an <see cref="EventSubscriptionDescriptor"/>. It applies in two forms.
/// </summary>
/// <remarks>
/// <para>
/// Every consumer is a <b>fan-out subscriber</b> — the event bus is pub/sub-only (ADR-0010). For
/// request/reply (one typed response), call a handler by type with <c>IHandlerSender</c>/<c>IHandler</c>
/// instead of the event bus.
/// </para>
/// <para>
/// <b>Handler form (preferred)</b> — on a class implementing <c>IHandler&lt;TEvent&gt;</c> (or
/// <c>IHandler&lt;TEvent, Result&lt;<see cref="Unit"/>&gt;&gt;</c>) whose request type <em>is</em> the
/// event. The consumer is a first-class unit of business logic dispatched through its full decorator
/// pipeline (tracing, resilience, validation, cache-invalidation); a failed <c>Result</c> surfaces as an
/// <see cref="EventConsumerFailedException"/> so the publishing plane's failure semantics apply.
/// </para>
/// <para>
/// <b>Method form (alternative)</b> — on a method of a <c>[Service]</c> class, for a small side
/// effect on a service you already have (no decorator pipeline). The consumed message type is the
/// method's message parameter, and the plane is taken from that type's marker
/// (<see cref="IDomainEvent"/> or <see cref="IIntegrationEvent"/>). The method returns
/// <c>void</c>/<c>Task</c>/<c>ValueTask</c>.
/// </para>
/// <example>
/// <code>
/// // Handler form (preferred)
/// [ConsumeEvent]
/// public sealed class ProjectInvoice : IHandler&lt;InvoiceCreated&gt; {
///     public ValueTask&lt;Result&gt; HandleAsync(InvoiceCreated e, CancellationToken ct) =&gt; ...;
/// }
///
/// // Method form (alternative)
/// [Service]
/// public sealed class InvoiceProjections(AppDbContext db) {
///     [ConsumeEvent(Order = 1)]
///     public ValueTask OnCreating(InvoiceCreating e, CancellationToken ct) =&gt; ...;
/// }
/// </code>
/// </example>
/// </remarks>
[AttributeUsage(AttributeTargets.Method | AttributeTargets.Class, AllowMultiple = false, Inherited = false)]
public sealed class ConsumeEventAttribute : Attribute {
    /// <summary>
    /// Relative invocation order among the consumers of the same <b>domain</b> event, ascending. Consumers with equal
    /// order run in a stable, generator-determined sequence.
    /// </summary>
    /// <remarks>
    /// A consumer of an integration event gets a delivery of its own, which waits for no other, so an order has no effect
    /// there (<c>ELEVT007</c>). Publish an event at the end of the consumer that has to come first.
    /// </remarks>
    public int Order { get; init; }

    /// <summary>
    /// The stable name under which the position of this consumer of an <b>integration</b> event and its deliveries are
    /// stored: dot-separated segments of letters, digits, <c>_</c> and <c>-</c>. Unless set it is <c>events.</c> and the
    /// consumer's full type name, with the method's name for a consumer on a method.
    /// </summary>
    /// <remarks>
    /// A consumer goes on where the one of its name was. Give a name before the class moves or is renamed, or list the
    /// former one in <see cref="Aliases"/>; else it starts anew, and what the former one had not handled waits untouched. A domain event is
    /// never stored, so a name has no effect there (<c>ELEVT007</c>).
    /// </remarks>
    public string? Name { get; init; }

    /// <summary>
    /// The names the consumer had before: it takes over the position and the waiting deliveries stored under them. The name of a
    /// consumer that set none is <c>events.</c> and its former full type name.
    /// </summary>
    public string[] Aliases { get; init; } = [];
}
