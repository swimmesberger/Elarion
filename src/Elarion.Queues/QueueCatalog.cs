using Elarion.Abstractions.Queues;

namespace Elarion.Queues;

/// <summary>The consumers of the composed host, by the names their messages are stored under, by queue and by message type.</summary>
internal sealed class QueueCatalog {
    private readonly Dictionary<string, QueueHandlerDescriptor> _byName = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Consumed> _byQueue = new(StringComparer.Ordinal);
    private readonly Dictionary<Type, QueueHandlerDescriptor> _byType = [];
    private readonly Dictionary<string, QueueHandlerDescriptor> _byDead = new(StringComparer.Ordinal);
    private readonly Dictionary<string, QueueHandlerDescriptor> _outside = new(StringComparer.Ordinal);

    /// <summary>What the consumers of one queue say about it.</summary>
    /// <param name="Name">Its name.</param>
    /// <param name="BatchSize">The most messages one call gets.</param>
    /// <param name="ExclusiveKeys">Whether the claim has to look at the keys that run.</param>
    /// <param name="HasKeys">Whether its messages have keys at all, so the claim has to look at those that are held.</param>
    /// <param name="OwnPlaces">Its places beside the shared ones, or <see langword="null"/>.</param>
    public sealed record Consumed(string Name, int BatchSize, bool ExclusiveKeys, bool HasKeys, int? OwnPlaces);

    public QueueCatalog(IEnumerable<QueueHandlerDescriptor> descriptors, IEnumerable<IQueueHandlerSource> sources) {
        foreach (var descriptor in descriptors.Concat(sources.SelectMany(static source => source.Handlers))) {
            Check(descriptor);
            foreach (var name in descriptor.Aliases.Prepend(descriptor.Name))
                if (!_byName.TryAdd(name, descriptor))
                    throw new InvalidOperationException(
                        $"Two consumers take the messages of the name '{name}'. A name has one consumer; give one of them another name.");

            foreach (var queue in QueuesOf(descriptor)) Add(descriptor, queue);

            if (descriptor.DeadOf is { } dead && !_byDead.TryAdd(dead, descriptor))
                throw new InvalidOperationException($"Two consumers take the dead messages of '{dead}'. Keep one.");

            if (descriptor.MessageType is { } type) _byType.Add(type, descriptor);
        }

        foreach (var (queue, consumer) in _outside)
            if (_byQueue.ContainsKey(queue))
                throw new InvalidOperationException(
                    $"The consumer '{consumer.Name}', which is outside the application, shares the queue '{queue}' with a handler. A worker would "
                    + "claim for one of them only; give each a queue of its own.");

        Names = [.. _byName.Where(static consumer => !consumer.Value.Outside).Select(static consumer => consumer.Key)];
        OutsideNames = [.. _byName.Where(static consumer => consumer.Value.Outside).Select(static consumer => consumer.Key)];
        OutsideQueues = [.. _outside.Keys.Order(StringComparer.Ordinal)];
        Queues = [.. _byQueue.Values.OrderBy(static queue => queue.Name, StringComparer.Ordinal)];
    }

    /// <summary>Every name the messages of a handler may be stored under: what a worker claims.</summary>
    public IReadOnlyList<string> Names { get; }

    /// <summary>Every name the messages of a consumer outside the application may be stored under.</summary>
    public IReadOnlyList<string> OutsideNames { get; }

    /// <summary>Every queue of a handler, by name.</summary>
    public IReadOnlyList<Consumed> Queues { get; }

    /// <summary>The queues whose consumer is outside the application, by name.</summary>
    public IReadOnlyList<string> OutsideQueues { get; }

    /// <summary>Whether a handler or a consumer outside takes the messages of the queue.</summary>
    public bool IsConsumed(string queue) {
        return _byQueue.ContainsKey(queue) || IsOutside(queue);
    }

    /// <summary>Whether the consumer of the queue is outside the application.</summary>
    public bool IsOutside(string queue) {
        return _outside.ContainsKey(queue);
    }

    /// <summary>Whether the messages of a consumer have keys. A layer that gives its messages keys says so by one of these.</summary>
    public static bool HasKeys(QueueHandlerDescriptor consumer) {
        return consumer.KeyOf is not null || consumer.ExclusiveKeys || consumer.InOrder;
    }

    /// <summary>
    /// Whether a key of the queue can be held. One this host has no consumer of may have keys: another node knows it.
    /// </summary>
    public bool MayHaveKeys(string queue) {
        if (_byQueue.TryGetValue(queue, out var consumed)) return consumed.HasKeys;

        return !_outside.TryGetValue(queue, out var outside) || HasKeys(outside);
    }

    public QueueHandlerDescriptor? Find(string name) {
        return _byName.GetValueOrDefault(name);
    }

    /// <summary>The consumer of the dead messages of <paramref name="consumer"/>, or <see langword="null"/>.</summary>
    public QueueHandlerDescriptor? DeadConsumerOf(QueueHandlerDescriptor consumer) {
        return _byDead.GetValueOrDefault(consumer.Name);
    }

    public Consumed? Queue(string queue) {
        return _byQueue.GetValueOrDefault(queue);
    }

    public QueueHandlerDescriptor For(Type messageType) {
        return _byType.GetValueOrDefault(messageType) ?? throw new InvalidOperationException(
            $"No composed module has a handler of the queue message '{messageType.FullName}'. Mark the type with [Queue(\"name\")], "
            + "and add an IHandler of it, or of a Batch of it, to a module this host composes. When its consumer is outside the "
            + "application, mark it with [ConsumedOutside] instead.");
    }

    /// <summary>The queue a message of <paramref name="name"/> waits in when it names <paramref name="queue"/>.</summary>
    public string QueueOf(string name, string? queue) {
        // One the host has no consumer of waits for a host that has: it is not refused.
        if (Find(name) is not { } descriptor) return queue ?? name;

        var queues = QueuesOf(descriptor);
        if (queue is null) return queues[0];

        return queues.Contains(queue, StringComparer.Ordinal)
            ? queue
            : throw new ArgumentException($"The consumer of '{name}' does not take messages of the queue '{queue}', only of "
                                          + $"{string.Join(", ", queues.Select(static known => $"'{known}'"))}.", nameof(queue));
    }

    private static void Check(QueueHandlerDescriptor descriptor) {
        if (descriptor.Outside) {
            if (descriptor.OpenAsync is not null || descriptor.DispatchAsync is not null || descriptor.BatchSize > 1 || descriptor.OwnPlaces is not null)
                throw new InvalidOperationException(
                    $"The consumer '{descriptor.Name}' is outside the application, so it has no OpenAsync, DispatchAsync, BatchSize or OwnPlaces.");
        }
        else if (descriptor.OpenAsync is null || descriptor.DispatchAsync is null)
            throw new InvalidOperationException(
                $"The consumer '{descriptor.Name}' has no OpenAsync or no DispatchAsync. Only one outside the application (Outside) goes without.");
    }

    /// <summary>The queues the messages of a consumer may wait in, the one they wait in unless they say otherwise in front.</summary>
    public static IReadOnlyList<string> QueuesOf(QueueHandlerDescriptor descriptor) {
        return descriptor.Queues.Count > 0 ? descriptor.Queues : [descriptor.Name];
    }

    private void Add(QueueHandlerDescriptor descriptor, string queue) {
        if (descriptor.Outside) {
            _outside.TryAdd(queue, descriptor);
            return;
        }

        if (!_byQueue.TryGetValue(queue, out var known)) {
            _byQueue.Add(queue, new Consumed(queue, descriptor.BatchSize, descriptor.ExclusiveKeys, HasKeys(descriptor), descriptor.OwnPlaces));
            return;
        }

        if (known.BatchSize > 1 || descriptor.BatchSize > 1)
            throw new InvalidOperationException(
                $"The consumer '{descriptor.Name}' shares the queue '{queue}', which one of its consumers handles in batches. A "
                + "queue of batches has one consumer; give it a queue of its own.");

        _byQueue[queue] = known with {
            ExclusiveKeys = known.ExclusiveKeys || descriptor.ExclusiveKeys,
            HasKeys = known.HasKeys || HasKeys(descriptor),
            OwnPlaces = known.OwnPlaces ?? descriptor.OwnPlaces
        };
    }
}
