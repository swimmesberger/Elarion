using System.Collections.Concurrent;
using System.Reflection;
using System.Text.Json;
using Elarion.Abstractions.Journals;
using Elarion.Abstractions.Messaging;
using Elarion.Abstractions.Serialization;

namespace Elarion.Messaging.Journals;

/// <summary>
/// How event types are stored, and the composed consumers of integration events (spec 0127). An event type is an entry of the
/// journal it is declared in, or of <see cref="Journal"/>.
/// </summary>
internal sealed class EventCatalog {
    /// <summary>The journal of the events whose type has none of its own.</summary>
    public const string Journal = "events";

    private readonly Dictionary<Type, StoredEvent> _ofJournals = [];
    private readonly HashSet<Type> _journalTypes = [];
    private readonly ConcurrentDictionary<Type, StoredEvent> _others = new();

    /// <param name="subscriptions">The composed consumers of events; none when another bus delivers the integration events.</param>
    /// <param name="journals">The composed journals.</param>
    public EventCatalog(IEnumerable<EventSubscriptionDescriptor> subscriptions, IEnumerable<JournalDescriptor> journals) {
        foreach (var journal in journals) {
            if (journal.JournalType is { } type) _journalTypes.Add(type);
            foreach (var entry in journal.Entries)
                if (typeof(IIntegrationEvent).IsAssignableFrom(entry.Type))
                    _ofJournals.TryAdd(entry.Type, new StoredEvent {
                        Type = entry.Type, Journal = journal.Name, Name = entry.Name, Aliases = entry.Aliases, KeyOf = journal.KeyOf,
                        Serialize = entry.Serialize, Deserialize = entry.Deserialize
                    });
        }

        Consumers = [
            .. subscriptions.Distinct()
                .Where(static subscription => subscription is { Plane: EventPlane.Integration, InvokeAsync: not null })
                .Select(ConsumerOf)
        ];
        var names = new Dictionary<string, Type>(StringComparer.Ordinal);
        foreach (var stored in Consumers.Select(static consumer => consumer.Event).Where(static stored => stored.Journal == Journal).Distinct())
            foreach (var name in stored.Aliases.Prepend(stored.Name))
                if (!names.TryAdd(name, stored.Type) && names[name] != stored.Type)
                    throw new InvalidOperationException(
                        $"The integration events '{names[name].FullName}' and '{stored.Type.FullName}' are both stored under '{name}', so a "
                        + "consumer of one would get the other. Give one of them another name with [JournalEntry(\"name\")].");
    }

    /// <summary>The composed consumers of integration events.</summary>
    public IReadOnlyList<EventConsumer> Consumers { get; }

    /// <summary>
    /// How an event published as <paramref name="published"/> is stored: as that type, or as its own when it is published as
    /// the type of its journal.
    /// </summary>
    public StoredEvent Of(Type published, object @event) {
        return _ofJournals.GetValueOrDefault(published) ?? _ofJournals.GetValueOrDefault(@event.GetType()) ?? Other(published);
    }

    /// <summary>How the events of <paramref name="type"/> are stored.</summary>
    public StoredEvent Of(Type type) {
        return _ofJournals.GetValueOrDefault(type) ?? Other(type);
    }

    private EventConsumer ConsumerOf(EventSubscriptionDescriptor subscription) {
        var consumer = subscription.ConsumerType ?? subscription.ServiceType;
        if (string.IsNullOrWhiteSpace(subscription.Name))
            throw new InvalidOperationException(
                $"The consumer '{consumer.FullName}' of the integration event '{subscription.EventType.FullName}' has no name its position "
                + "could be stored under. The build names every [ConsumeEvent]; set "
                + $"{nameof(EventSubscriptionDescriptor)}.{nameof(EventSubscriptionDescriptor.Name)} on one written by hand.");

        if (_journalTypes.Contains(subscription.EventType) && !_ofJournals.ContainsKey(subscription.EventType))
            throw new InvalidOperationException(
                $"The consumer '{consumer.FullName}' takes every entry of the journal '{subscription.EventType.FullName}'. [ConsumeEvent] takes "
                + "one type of event: name one that derives from it, or read the journal with [ConsumeJournal].");

        return new EventConsumer(subscription, Of(subscription.EventType), consumer.Name);
    }

    // Read from the type: it may live in a contract assembly without a generator, and publisher and consumer have to agree on
    // the name without knowing each other.
    private StoredEvent Other(Type type) {
        return _others.GetOrAdd(type, static type => {
            var declared = type.GetCustomAttribute<JournalEntryAttribute>(false);
            return new StoredEvent {
                Type = type, Journal = Journal, Name = declared?.Name ?? type.FullName!, Aliases = declared?.Aliases ?? [],
                Serialize = (@event, options) => JsonSerializer.Serialize(@event, options.GetTypeInfo(type)),
                Deserialize = (body, options) => JsonSerializer.Deserialize(body, options.GetTypeInfo(type))
                                                 ?? throw new JsonException($"The stored event of type '{type.FullName}' is null.")
            };
        });
    }
}

/// <summary>An event type as it is stored.</summary>
internal sealed record StoredEvent {
    public required Type Type { get; init; }
    public required string Journal { get; init; }
    public required string Name { get; init; }
    public required IReadOnlyList<string> Aliases { get; init; }

    /// <summary>The key of an event, or <see langword="null"/> for one of a journal without a key.</summary>
    public Func<object, string>? KeyOf { get; init; }

    public required Func<object, JsonSerializerOptions, string> Serialize { get; init; }
    public required Func<string, JsonSerializerOptions, object> Deserialize { get; init; }

    /// <summary>Reads a stored event.</summary>
    /// <exception cref="UnreadablePayloadException">This build cannot read it.</exception>
    public object Read(string body, JsonSerializerOptions options) {
        try {
            return Deserialize(body, options);
        }
        catch (Exception ex) {
            throw UnreadablePayloadException.Of(ex, Type, options);
        }
    }
}

/// <summary>A consumer of an integration event.</summary>
/// <param name="Subscription">The consumer as the generator registered it.</param>
/// <param name="Event">How its events are stored.</param>
/// <param name="TypeName">The name of its class, for the metrics.</param>
internal sealed record EventConsumer(EventSubscriptionDescriptor Subscription, StoredEvent Event, string TypeName);
