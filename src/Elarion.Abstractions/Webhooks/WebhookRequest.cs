namespace Elarion.Abstractions.Webhooks;

/// <summary>A call that says it is a webhook, as an <see cref="IWebhookScheme"/> gets it.</summary>
/// <param name="header">Answers the value of a header, or <see langword="null"/>.</param>
public sealed class WebhookRequest(Func<string, string?> header) {
    /// <summary>The method, <c>POST</c>.</summary>
    public string Method { get; init; } = "POST";

    /// <summary>When it arrived, by the clock of the host.</summary>
    public required DateTimeOffset ReceivedAt { get; init; }

    /// <summary>The bytes of the body as they arrived. They are gone when the scheme has answered.</summary>
    public ReadOnlyMemory<byte> Body { get; init; }

    /// <summary>
    /// The value of a header, whatever the case of its name. <see langword="null"/> when it is missing, and also when it came twice: nobody
    /// can say which one counts.
    /// </summary>
    /// <param name="name">The name of the header.</param>
    public string? Header(string name) {
        ArgumentException.ThrowIfNullOrEmpty(name);
        return header(name);
    }
}
