using Elarion.Abstractions.Queues;

namespace Elarion.Queues;

/// <summary>How the key of a message is stored. The generated <c>KeyOf</c> puts the name of the queue before the value.</summary>
internal static class QueueKeys {
    /// <summary>The stored key of a value that the application names.</summary>
    /// <exception cref="InvalidOperationException">The queue has no key.</exception>
    public static string Of(QueueHandlerDescriptor queue, MessageKey key) {
        return queue.KeyOf is null
            ? throw new InvalidOperationException($"The queue '{queue.Name}' has no key; name a member with [Queue(…, Key = nameof(…))].")
            : $"{queue.Name}:{key.Text}";
    }
}
