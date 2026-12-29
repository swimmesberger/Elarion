namespace Elarion.Abstractions.Webhooks;

/// <summary>
/// The base of a webhook receiver's record (spec 0160, ADR-0313): one webhook of a sender outside the application, whose signature was
/// checked. A record that derives from it and has <see cref="WebhookReceiverAttribute"/> is the message its handler gets from a queue.
/// </summary>
/// <remarks>
/// <para>
/// A sender repeats a webhook, and sends two in any order. The endpoint takes one <see cref="Id"/> once within 30 days. A handler that must
/// never do its work twice uses a key of the business, such as the id of the payment, and one that needs the present state asks the sender.
/// </para>
/// <para>The endpoint fills the members; a record that derives from it adds none that is required.</para>
/// </remarks>
public abstract record ReceivedWebhook {
    /// <summary>The id the sender gave it, the same each time it is sent.</summary>
    public string Id { get; init; } = "";

    /// <summary>What happened, in the words of the sender; empty when the body does not say it.</summary>
    public string Type { get; init; } = "";

    /// <summary>When it was sent, as the sender signed it; <see langword="null"/> from a sender that signs no time.</summary>
    public DateTimeOffset? SentAt { get; init; }

    /// <summary>When it arrived.</summary>
    public DateTimeOffset ReceivedAt { get; init; }

    /// <summary>The account in the URL it was sent to, <c>/webhooks/{receiver}/{account}</c>, or <see langword="null"/>.</summary>
    public string? Account { get; init; }

    /// <summary>The body, as the sender wrote it.</summary>
    public string Body { get; init; } = "";
}
