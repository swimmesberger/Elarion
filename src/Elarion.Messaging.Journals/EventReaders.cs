using Elarion.Abstractions.Journals;
using Elarion.Abstractions.Pipeline;
using Elarion.Abstractions.Queues;
using Microsoft.Extensions.DependencyInjection;

namespace Elarion.Messaging.Journals;

/// <summary>
/// Each consumer of an integration event as a consumer of the event's journal, which sends every event on as a message of its
/// own in the transaction that moves its position (ADR-0275, point 20).
/// </summary>
/// <remarks>
/// One reader for all consumers would write the same messages with fewer positions. But in a rolling deployment a node of the
/// old build may run it, and it would pass over a consumer it does not know.
/// </remarks>
internal sealed class EventReaders(EventCatalog events) : IJournalConsumerSource {
    private const int BatchSize = 500;

    /// <inheritdoc />
    public IReadOnlyList<JournalConsumerDescriptor> Consumers { get; } = [
        .. events.Consumers.Select(consumer => new JournalConsumerDescriptor {
            Name = consumer.Subscription.Name,
            Aliases = consumer.Subscription.Aliases,
            Journal = consumer.Event.Journal,
            EntryNames = [consumer.Event.Name, .. consumer.Event.Aliases],
            BatchSize = BatchSize,
            OpenAsync = static (_, entries, _) => new ValueTask<object>(entries),
            DispatchAsync = async (services, entries, ct) => {
                await SendAsync(services, consumer, (IReadOnlyList<StoredEntry>)entries, ct).ConfigureAwait(false);
                return null;
            }
        })
    ];

    private static async ValueTask SendAsync(IServiceProvider services, EventConsumer consumer, IReadOnlyList<StoredEntry> entries,
        CancellationToken ct) {
        await using var unit = await services.GetRequiredService<IUnitOfWork>().BeginAsync(UnitOfWorkOptions.Default, ct).ConfigureAwait(false);
        // First, so one whose entries another node has by now writes nothing.
        await services.GetRequiredService<IMessageContext>().CompleteAsync(ct).ConfigureAwait(false);
        var name = EventDeliveries.NameOf(consumer.Subscription.Name);
        await services.GetRequiredService<IQueueStore>().EnqueueManyAsync([
            .. entries.Select(entry => new StoredMessage {
                Id = entry.MessageId, Name = name, Queue = EventDeliveries.Queue, Body = EventDelivery.Write(entry.Id, entry.Body),
                TraceParent = entry.TraceParent
            })
        ], ct).ConfigureAwait(false);
        await unit.CommitAsync(ct).ConfigureAwait(false);
    }
}
