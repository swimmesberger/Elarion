using System.Buffers;
using System.Globalization;
using System.Net;
using System.Text.Encodings.Web;
using System.Text.Json;
using Elarion.Abstractions;

namespace Elarion.Mail;

/// <summary>
/// The body of <c>POST /emails</c>. A service compares the bytes of two calls with one key, and an old mail is tried again by a new
/// version of the application: the order of the members, their encoding and what is left out never change (FR-011).
/// </summary>
internal static class MailBody {
    // Not the default one, which writes six bytes for each angle bracket of an HTML part.
    private static readonly JsonWriterOptions Options = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping, SkipValidation = true };

    public static ReadOnlyMemory<byte> Write(MailService service, MailToSend mail) {
        var isRelay = service == MailService.Relay;
        var files = mail.Attachments.Sum(static file => (long)file.Bytes.Length) + mail.InlineImages.Sum(static image => (long)image.File.Bytes.Length);
        var buffer = new ArrayBufferWriter<byte>((int)Math.Min(files * 4 / 3 + 4096 + (mail.Text?.Length ?? 0) + (mail.Html?.Length ?? 0), int.MaxValue / 2));
        using (var json = new Utf8JsonWriter(buffer, Options)) {
            json.WriteStartObject();
            // A relay fixes the sender itself and refuses another one.
            if (!isRelay && mail.From is not null) json.WriteString("from", mail.From);
            json.WriteString("to", mail.To);
            json.WriteString("subject", mail.Subject);
            if (mail.ReplyTo is not null) json.WriteString("reply_to", mail.ReplyTo);
            if (!string.IsNullOrEmpty(mail.Text)) json.WriteString("text", mail.Text);
            if (!string.IsNullOrEmpty(mail.Html)) json.WriteString("html", mail.Html);
            if (mail.Attachments.Count + mail.InlineImages.Count > 0) {
                json.WriteStartArray("attachments");
                foreach (var file in mail.Attachments) WriteFile(json, file, null);
                foreach (var image in mail.InlineImages) WriteFile(json, image.File, image.ContentId);
                json.WriteEndArray();
            }

            if (mail.Unsubscribe is { } unsubscribe) {
                json.WriteStartObject("headers");
                json.WriteString("List-Unsubscribe", $"<{unsubscribe.AbsoluteUri}>");
                json.WriteString("List-Unsubscribe-Post", "List-Unsubscribe=One-Click");
                json.WriteEndObject();
            }

            if (isRelay)
                json.WriteString("expires_at", mail.ExpiresAt.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.ffffff'Z'", CultureInfo.InvariantCulture));
            json.WriteEndObject();
        }

        return buffer.WrittenMemory;
    }

    private static void WriteFile(Utf8JsonWriter json, ElarionFile file, string? contentId) {
        json.WriteStartObject();
        json.WriteString("filename", file.FileName);
        json.WriteBase64String("content", file.Bytes.Span);
        json.WriteString("content_type", file.ContentType);
        if (contentId is not null) json.WriteString("content_id", contentId);
        json.WriteEndObject();
    }
}

/// <summary>
/// A body that knows whether it was asked for: only a connected, and with TLS an authenticated, stream asks. Without it the service
/// cannot have the mail, whatever the call failed with (FR-020).
/// </summary>
internal sealed class MailRequestContent : HttpContent {
    private readonly ReadOnlyMemory<byte> _body;

    public MailRequestContent(ReadOnlyMemory<byte> body) {
        _body = body;
        Headers.TryAddWithoutValidation("Content-Type", "application/json");
    }

    public bool WasAskedFor { get; private set; }

    /// <inheritdoc />
    protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) {
        return SerializeToStreamAsync(stream, context, CancellationToken.None);
    }

    /// <inheritdoc />
    protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken cancellationToken) {
        WasAskedFor = true;
        return stream.WriteAsync(_body, cancellationToken).AsTask();
    }

    /// <inheritdoc />
    protected override bool TryComputeLength(out long length) {
        length = _body.Length;
        return true;
    }
}
