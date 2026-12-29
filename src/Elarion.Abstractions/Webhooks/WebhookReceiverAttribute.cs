namespace Elarion.Abstractions.Webhooks;

/// <summary>
/// Declares a receiver of webhooks: the host answers <c>POST /webhooks/{name}</c>, checks the signature, takes each webhook once, and the
/// <c>IHandler&lt;T&gt;</c> of the record handles it from the queue <c>webhooks.{name}</c>.
/// </summary>
/// <remarks>
/// The package <c>Elarion.WebhookReceivers.AspNetCore</c> does it. The secrets are in <c>Elarion:WebhookReceivers:{name}:Secrets</c>, or come
/// from an <see cref="IWebhookSources"/> of the application.
/// </remarks>
/// <example>
/// <code>
/// [WebhookReceiver("payments")]
/// public sealed record PaymentWebhook : ReceivedWebhook;
///
/// public sealed class BookPayment(ISqlSession db) : IHandler&lt;PaymentWebhook&gt; { … }
/// </code>
/// </example>
/// <param name="name">Lower-case letters, digits and <c>-</c>: a part of the URL, and the name of the queue.</param>
[AttributeUsage(AttributeTargets.Class, Inherited = false)]
public sealed class WebhookReceiverAttribute(string name) : Attribute {
    /// <summary>What the queue of a receiver starts with; the name follows.</summary>
    public const string QueuePrefix = "webhooks.";

    /// <summary>The name of the receiver.</summary>
    public string Name { get; } = name;

    /// <summary>
    /// Former names. The URLs that senders still have go on working, and so do the messages that wait.
    /// </summary>
    public string[] Aliases { get; init; } = [];

    /// <summary>
    /// The class that checks a webhook of this sender, an <see cref="IWebhookScheme"/> with a constructor without parameters.
    /// <see langword="null"/> for a sender that follows Standard Webhooks.
    /// </summary>
    public Type? Scheme { get; init; }
}
