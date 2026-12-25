using Elarion.Abstractions.Queues;

namespace Elarion.Queues;

/// <summary>The consumers of the composed host, by the names their messages are stored under, by queue and by message type.</summary>
internal sealed class QueueCatalog {
    private readonly Dictionary<string, QueueHandlerDescriptor> _byName = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Consumed> _byQueue = new(StringComparer.Ordinal);
    private readonly Dictionary<Type, QueueHandlerDescriptor> _byType = [];
    private readonly Dictionary<string, QueueHandlerDescriptor> _byDead = new(StringComparer.Ordinal);

    /// <summary>What the consumers of one queue say about it.</summary>
    /// <param name="Name">Its name.</param>
    /// <param name="BatchSize">The most messages one call gets.</param>
    /// <param name="ExclusiveKeys">Whether the claim has to look at the keys that run.</param>
    /// <param name="OwnPlaces">Its places beside the shared ones, or <see langword="null"/>.</param>
    public sealed record Consumed(string Name, int BatchSize, bool ExclusiveKeys, int? OwnPlaces);

    public QueueCatalog(IEnumerable<QueueHandlerDescriptor> descriptors, IEnumerable<IQueueHandlerSource> sources) {
        foreach (var descriptor in descriptors.Concat(sources.SelectMany(static source => source.Handlers))) {
            foreach (var name in descriptor.Aliases.Prepend(descriptor.Name))
                if (!_byName.TryAdd(name, descriptor))
                    throw new InvalidOperationException(
                        $"Two consumers take the messages of the name '{name}'. A name has one consumer; give one of them another name.");

            foreach (var queue in QueuesOf(descriptor)) Add(descriptor, queue);

            if (descriptor.DeadOf is { } dead && !_byDead.TryAdd(dead, descriptor))
                throw new InvalidOperationException($"Two consumers take the dead messages of '{dead}'. Keep one.");

            if (descriptor.MessageType is { } type) _byType.Add(type, descriptor);
        }

        Names = [.. _byName.Keys];
        Queues = [.. _byQueue.Values.OrderBy(static queue => queue.Name, StringComparer.Ordinal)];
    }

    /// <summary>Every name a message may be stored under.</summary>
    public IReadOnlyList<string> Names { get; }

    /// <summary>Every queue, by name.</summary>
    public IReadOnlyList<Consumed> Queues { get; }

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
            + "and add an IHandler of it, or of a Batch of it, to a module this host composes.");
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

    private static IReadOnlyList<string> QueuesOf(QueueHandlerDescriptor descriptor) {
        return descriptor.Queues.Count > 0 ? descriptor.Queues : [descriptor.Name];
    }

    private void Add(QueueHandlerDescriptor descriptor, string queue) {
        if (!_byQueue.TryGetValue(queue, out var known)) {
            _byQueue.Add(queue, new Consumed(queue, descriptor.BatchSize, descriptor.ExclusiveKeys, descriptor.OwnPlaces));
            return;
        }

        if (known.BatchSize > 1 || descriptor.BatchSize > 1)
            throw new InvalidOperationException(
                $"The consumer '{descriptor.Name}' shares the queue '{queue}', which one of its consumers handles in batches. A "
                + "queue of batches has one consumer; give it a queue of its own.");

        _byQueue[queue] = known with {
            ExclusiveKeys = known.ExclusiveKeys || descriptor.ExclusiveKeys,
            OwnPlaces = known.OwnPlaces ?? descriptor.OwnPlaces
        };
    }
}
