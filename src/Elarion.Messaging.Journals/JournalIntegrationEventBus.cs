using Elarion.Abstractions.Journals;
using Elarion.Abstractions.Messaging;
using Elarion.Abstractions.Serialization;

namespace Elarion.Messaging.Journals;

/// <summary>
/// The <see cref="IIntegrationEventBus"/> of a host with journals (spec 0127): a publish appends one entry on the scope's SQL
/// session, whoever consumes it, so the event commits or rolls back with the publisher's work.
/// </summary>
internal sealed class JournalIntegrationEventBus(EventCatalog events, IJournalStore journals, IElarionJsonSerialization json, TimeProvider time)
    : ITransactionalEventBus {
    /// <inheritdoc />
    public ValueTask PublishAsync<TEvent>(TEvent @event, CancellationToken ct = default) where TEvent : IIntegrationEvent {
        ArgumentNullException.ThrowIfNull(@event);
        EventTelemetry.RecordPublish(typeof(TEvent).Name, EventPlane.Integration);
        var stored = events.Of(typeof(TEvent), @event);
        return journals.AppendAsync(stored.Journal, [
            new NewEntry {
                Id = Guid.CreateVersion7(time.GetUtcNow()), Name = stored.Name, Body = stored.Serialize(@event, json.Options),
                Key = stored.KeyOf?.Invoke(@event)
            }
        ], ct);
    }
}
