using Elarion.Abstractions.Webhooks;

namespace Elarion.Webhooks;

/// <summary>
/// The receivers of the host, whose URLs <c>app.MapElarion()</c> maps (spec 0160). <c>Elarion.WebhookReceivers.AspNetCore</c> registers it, and
/// a host with a receiver and without one does not start. An application declares a receiver with <see cref="WebhookReceiverAttribute"/> and
/// does not use this; a test host finds the URL of a receiver with it.
/// </summary>
public interface IWebhookReceivers {
    /// <summary>What the URL of a receiver starts with, <c>/webhooks</c>.</summary>
    string Path { get; }

    /// <summary>All of them, by name.</summary>
    IReadOnlyList<WebhookReceiverDescriptor> All { get; }
}
