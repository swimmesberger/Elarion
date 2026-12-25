using Elarion.Abstractions.Queues;

namespace Elarion.Queues;

/// <summary>The consumers of the composed host, by the names their messages are stored under and by message type.</summary>
internal sealed class QueueCatalog {
    private readonly Dictionary<string, QueueHandlerDescriptor> _byName = new(StringComparer.Ordinal);
    private readonly Dictionary<Type, QueueHandlerDescriptor> _byType = [];

    public QueueCatalog(IEnumerable<QueueHandlerDescriptor> descriptors) {
        foreach (var descriptor in descriptors) {
            foreach (var name in descriptor.Aliases.Prepend(descriptor.Name))
                if (!_byName.TryAdd(name, descriptor))
                    throw new InvalidOperationException(
                        $"Two consumers take the messages of the queue '{name}'. A queue has one consumer; give one of them another name.");

            if (descriptor.MessageType is { } type) _byType.Add(type, descriptor);
        }

        Names = [.. _byName.Keys];
    }

    public IReadOnlyList<string> Names { get; }

    public QueueHandlerDescriptor? Find(string name) {
        return _byName.GetValueOrDefault(name);
    }

    public QueueHandlerDescriptor For(Type messageType) {
        return _byType.GetValueOrDefault(messageType) ?? throw new InvalidOperationException(
            $"No composed module has a handler of the queue message '{messageType.FullName}'. Mark the type with [Queue(\"name\")], "
            + "and add an IHandler of it, or of a Batch of it, to a module this host composes.");
    }
}
