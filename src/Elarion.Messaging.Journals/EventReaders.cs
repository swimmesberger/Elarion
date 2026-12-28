using Elarion.Abstractions.Journals;
using Elarion.Abstractions.Pipeline;
using Elarion.Abstractions.Queues;
using Elarion.Abstractions.Serialization;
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
internal sealed class EventReaders(EventCatalog events, IElarionJsonSerialization json) : IJournalConsumerSource {
    private const int BatchSize = 500;
    private const int MaxRoleLength = 200;

    /// <inheritdoc />
    public IReadOnlyList<JournalConsumerDescriptor> Consumers { get; } = [
        .. events.Consumers.Select(consumer => new JournalConsumerDescriptor {
            Name = consumer.Subscription.Name,
            Aliases = consumer.Subscription.Aliases,
            Journal = consumer.Event.Journal,
            EntryNames = [consumer.Event.Name, .. consumer.Event.Aliases],
            BatchSize = BatchSize,
            // Only a consumer that names a role by the event reads it here; one this build cannot read then waits, as its delivery
            // would.
            OpenAsync = (_, entries, _) => new ValueTask<object>(entries.Select(entry => new EventEntry(entry,
                consumer.Subscription.ResolveDeliveryRole is null ? null : consumer.Event.Deserialize(entry.Body, json.Options))).ToArray()),
            DispatchAsync = async (services, entries, ct) => {
                await SendAsync(services, consumer, (EventEntry[])entries, ct).ConfigureAwait(false);
                return null;
            }
        })
    ];

    private static async ValueTask SendAsync(IServiceProvider services, EventConsumer consumer, EventEntry[] entries,
        CancellationToken ct) {
        await using var unit = await services.GetRequiredService<IUnitOfWork>().BeginAsync(UnitOfWorkOptions.Default, ct).ConfigureAwait(false);
        // First, so one whose entries another node has by now writes nothing.
        await services.GetRequiredService<IMessageContext>().CompleteAsync(ct).ConfigureAwait(false);
        var name = EventDeliveries.NameOf(consumer.Subscription.Name);
        await services.GetRequiredService<IQueueStore>().EnqueueManyAsync([
            .. entries.Select(read => new StoredMessage {
                Id = read.Entry.MessageId, Name = name, Queue = EventDeliveries.Queue, Body = EventDelivery.Write(read.Entry.Id, read.Entry.Body),
                Role = RoleOf(services, consumer, read.Event), TraceParent = read.Entry.TraceParent
            })
        ], ct).ConfigureAwait(false);
        await unit.CommitAsync(ct).ConfigureAwait(false);
    }

    private static string? RoleOf(IServiceProvider services, EventConsumer consumer, object? read) {
        if (read is null || consumer.Subscription.ResolveDeliveryRole is not { } resolve) return null;

        var role = resolve(services, read);
        if (role is not null && (string.IsNullOrWhiteSpace(role) || role.Length > MaxRoleLength))
            throw new InvalidOperationException(
                $"The consumer '{consumer.Subscription.Name}' names a role that cannot be one: a role is the name of a role lease, not blank "
                + $"and at most {MaxRoleLength} characters long.");

        return role;
    }

    /// <summary>An entry of the journal.</summary>
    /// <param name="Entry">The entry.</param>
    /// <param name="Event">Its event, when the consumer names a role by it.</param>
    private readonly record struct EventEntry(StoredEntry Entry, object? Event);
}
