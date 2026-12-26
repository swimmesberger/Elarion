using System.Buffers;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace Elarion.WebPush;

/// <summary>
/// A notification to deliver through Web Push. Serialized as the <c>{title, body, url, tag}</c> JSON
/// payload the <c>@swimmesberger/elarion-webpush</c> service-worker module displays; recipients,
/// triggers, and the text itself stay application concerns.
/// </summary>
/// <example>
/// <code>
/// await sender.SendToUsersAsync([ownerId], new WebPushMessage {
///     Title = "Deploy failed",
///     Body = "api@4f2c1e failed its health check.",
///     Url = "/deploys/4f2c1e",
///     Tag = "deploy-4f2c1e",
///     Urgency = WebPushUrgency.High,
/// }, ct);
/// </code>
/// </example>
public sealed record WebPushMessage {
    /// <summary>The notification title.</summary>
    public required string Title { get; init; }

    /// <summary>The notification body text.</summary>
    public required string Body { get; init; }

    /// <summary>
    /// Where a click on the notification navigates (absolute or app-relative). The service worker focuses
    /// an open client at that URL or opens a new one.
    /// </summary>
    public string? Url { get; init; }

    /// <summary>
    /// A replacement key: the browser replaces a displayed notification with the same tag, so a burst of
    /// updates for one thing shows as its latest state. It travels in the payload only — never as the
    /// RFC 8030 <c>Topic</c> header, which Apple's push service rejects — so a device that was offline may
    /// still receive every queued message, each replacing the last as it is shown.
    /// </summary>
    public string? Tag { get; init; }

    /// <summary>How urgently the push service should deliver (RFC 8030 <c>Urgency</c>); affects battery use.</summary>
    public WebPushUrgency Urgency { get; init; } = WebPushUrgency.Normal;

    /// <summary>
    /// How long the push service keeps the message for an offline device (RFC 8030 <c>TTL</c>);
    /// <see langword="null"/> uses <see cref="WebPushOptions.DefaultTimeToLive"/>. <see cref="TimeSpan.Zero"/>
    /// means "deliver now or drop".
    /// </summary>
    public TimeSpan? TimeToLive { get; init; }

    /// <summary>
    /// The <c>{title, body, url, tag}</c> JSON payload the service-worker module reads, before it is encrypted for a device.
    /// </summary>
    /// <exception cref="ArgumentException">It is larger than one push message can carry.</exception>
    public byte[] ToPayload() {
        // Written directly rather than through the canonical serializer: it is a fixed browser-facing contract, not an
        // application DTO, and must not change shape with the host's JSON configuration.
        var buffer = new ArrayBufferWriter<byte>(256);
        // Relaxed escaping: the payload is encrypted JSON read by JSON.parse, never embedded in HTML, and
        // escaping every non-ASCII character would spend the 3993-byte budget on \uXXXX sequences.
        using (var writer = new Utf8JsonWriter(buffer,
                   new JsonWriterOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping })) {
            writer.WriteStartObject();
            writer.WriteString("title", Title);
            writer.WriteString("body", Body);
            if (Url is not null) writer.WriteString("url", Url);
            if (Tag is not null) writer.WriteString("tag", Tag);
            writer.WriteEndObject();
        }

        if (buffer.WrittenCount > WebPushEncryption.MaxPlaintextLength)
            throw new ArgumentException(
                $"The Web Push message serializes to {buffer.WrittenCount} bytes; at most "
                + $"{WebPushEncryption.MaxPlaintextLength} fit one push message. Shorten the text and let the "
                + "notification's URL lead to the details.");
        return buffer.WrittenSpan.ToArray();
    }
}

/// <summary>The RFC 8030 <c>Urgency</c> of a push message.</summary>
public enum WebPushUrgency {
    /// <summary>Deliver only when the device is on power and Wi-Fi (<c>very-low</c>).</summary>
    VeryLow,

    /// <summary>Deliver when the device is on power or Wi-Fi (<c>low</c>).</summary>
    Low,

    /// <summary>Deliver unless the device is in a low-battery state (<c>normal</c>, the default).</summary>
    Normal,

    /// <summary>Deliver immediately, even on low battery (<c>high</c>) — reserve for time-critical alerts.</summary>
    High
}
