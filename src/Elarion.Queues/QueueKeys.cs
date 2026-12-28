using Elarion.Abstractions.Queues;
using Elarion.AmbientTenant;

namespace Elarion.Queues;

/// <summary>How the key of a message is stored. The generated <c>KeyOf</c> puts the name of the queue before the value.</summary>
internal static class QueueKeys {
    /// <summary>The stored key of a value that the application names.</summary>
    /// <exception cref="InvalidOperationException">The queue has no key.</exception>
    public static string Of(IServiceProvider services, QueueHandlerDescriptor queue, MessageKey key) {
        return queue.KeyOf is null
            ? throw new InvalidOperationException($"The queue '{queue.Name}' has no key; name a member with [Queue(…, Key = nameof(…))].")
            : InTenant(services, $"{queue.Name}:{key.Text}");
    }

    /// <summary>Two tenants may have the same key, and neither waits for the other.</summary>
    public static string InTenant(IServiceProvider services, string key) {
        return TenantLabel.Read(services) is { } tenant ? $"{tenant}/{key}" : key;
    }
}
