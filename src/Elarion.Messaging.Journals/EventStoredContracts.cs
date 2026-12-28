using Elarion.Abstractions;
using Elarion.Abstractions.Contracts;

namespace Elarion.Messaging.Journals;

/// <summary>
/// The integration events without a journal of their own that this host consumes. One that nobody here consumes is read by
/// nobody here; the others are entries of their journal, which names them.
/// </summary>
internal sealed class EventStoredContracts(EventCatalog events) : IStoredContracts {
    public IReadOnlyList<StoredContract> Contracts { get; } = [
        .. events.Consumers.Where(static consumer => consumer.Event.Journal == EventCatalog.Journal)
            .GroupBy(static consumer => consumer.Event)
            .Select(static consumers => new StoredContract {
                Kind = StoredContractKinds.Entries, Name = NameOf(consumers.Key.Name),
                Aliases = [.. consumers.Key.Aliases.Select(NameOf)], PayloadType = consumers.Key.Type,
                // A method marked [ConsumeEvent] gets the event as it is; a handler's pipeline validates it.
                IsHandled = consumers.Any(static consumer => consumer.Subscription.ServiceType is { IsGenericType: true } service
                                                             && service.GetGenericTypeDefinition() == typeof(IHandler<,>))
            })
    ];

    // An event is an entry of a journal, and its delivery a message: both read them.
    /// <inheritdoc />
    public IAsyncEnumerable<StoredContractRows> CheckAsync(IServiceProvider services, CancellationToken cancellationToken) {
        return AsyncEnumerable.Empty<StoredContractRows>();
    }

    private static string NameOf(string @event) {
        return $"{EventCatalog.Journal}/{@event}";
    }
}
