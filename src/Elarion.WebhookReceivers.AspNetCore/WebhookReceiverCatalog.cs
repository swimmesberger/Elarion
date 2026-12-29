using Elarion.Abstractions.Webhooks;
using Elarion.Webhooks;

namespace Elarion.WebhookReceivers.AspNetCore;

/// <summary>The receivers of the modules that are switched on.</summary>
internal sealed class WebhookReceiverCatalog : IWebhookReceivers {
    public WebhookReceiverCatalog(IEnumerable<WebhookReceiverDescriptor> receivers, WebhookReceiversOptions options) {
        options.Check();
        Path = options.Path;
        All = [.. receivers.OrderBy(static receiver => receiver.Name, StringComparer.Ordinal)];
        var owners = new Dictionary<string, WebhookReceiverDescriptor>(StringComparer.Ordinal);
        foreach (var receiver in All)
        foreach (var name in receiver.Aliases.Prepend(receiver.Name).Distinct(StringComparer.Ordinal))
            // Within one assembly the build says it (ELWHK010).
            if (!owners.TryAdd(name, receiver))
                throw new InvalidOperationException(
                    $"The webhook receiver '{name}' is declared by {owners[name].Type.FullName} and by {receiver.Type.FullName}. A webhook goes to one "
                    + "receiver, so give each its own name.");
    }

    /// <inheritdoc />
    public string Path { get; }

    /// <inheritdoc />
    public IReadOnlyList<WebhookReceiverDescriptor> All { get; }
}
