using System.Diagnostics;
using Elarion.Abstractions.Messaging;
using Elarion.Abstractions.MultiTenancy;
using Elarion.Messaging;

namespace Elarion.Messaging.InMemory;

/// <summary>
/// In-process <see cref="IIntegrationEventBus"/>: records integration events into the scope's
/// buffer for after-commit delivery rather than delivering them inline.
/// </summary>
/// <remarks>
/// Inside a transaction (the SQL session's, or one an EF Core context runs itself) the event waits for the commit;
/// outside one it goes to the delivery pump at once (see <see cref="EventDispatchScope"/>).
/// <para>
/// The publisher's tenant, when its scope has one, travels with the event, and the consumers run in a scope inside that
/// tenant (ADR-0166). A system scope is not carried: a consumer of an event published across every tenant runs without
/// one, as a consumer of an event published without a tenant does.
/// </para>
/// </remarks>
internal sealed class InMemoryIntegrationEventBus(EventDispatchScope scope, ITenantContext? tenant = null)
    : IIntegrationEventBus {
    public ValueTask PublishAsync<TEvent>(TEvent @event, CancellationToken ct = default)
        where TEvent : IIntegrationEvent {
        ArgumentNullException.ThrowIfNull(@event);

        EventTelemetry.RecordPublish(typeof(TEvent).Name, EventPlane.Integration);

        // The per-publish message id: the in-memory tier delivers each envelope once, but assigning the id keeps
        // the consumer-visible contract (IEventContext.MessageId, the inbox key) identical to the durable bus's.
        var context =
            new EventContext<TEvent>(@event, Guid.CreateVersion7(), EventPlane.Integration, Guid.CreateVersion7());
        // Capture the publisher's trace context and tenant now — delivery happens after commit on a pump thread
        // where Activity.Current is long gone and the publisher's scope may be disposed.
        return scope.PublishAsync(
            new EventEnvelope(@event, typeof(TEvent), context, Activity.Current?.Context ?? default, PublisherTenant()),
            ct);
    }

    private string? PublisherTenant() {
        return tenant is { IsSystemScope: false, TenantId: { } tenantId } ? tenantId : null;
    }
}
