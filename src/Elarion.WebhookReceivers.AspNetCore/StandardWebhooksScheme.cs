using System.Globalization;
using System.Text.Json;
using Elarion.Abstractions.Webhooks;
using Elarion.WebhookSignatures;

namespace Elarion.WebhookReceivers.AspNetCore;

/// <summary>
/// The scheme of a receiver that names none: Standard Webhooks, version 1 (spec 0160, FR-007), with its own headers or with those of Svix,
/// whose names start with <c>svix-</c>. Never with some of each.
/// </summary>
internal sealed class StandardWebhooksScheme : IWebhookScheme {
    public static StandardWebhooksScheme Instance { get; } = new();

    private readonly record struct Headers(string Id, string Time, DateTimeOffset SentAt, string Signature);

    /// <inheritdoc />
    public WebhookRefusal? CheckHeaders(WebhookRequest request) {
        return Read(request) is not { } headers ? WebhookRefusal.Headers
            : WebhookTimes.IsNow(headers.SentAt, request.ReceivedAt) ? null
            : WebhookRefusal.Time;
    }

    /// <inheritdoc />
    public VerifiedWebhook? Verify(WebhookRequest request, IReadOnlyList<string> secrets) {
        if (Read(request) is not { } headers) return null;

        var content = StandardWebhooks.ContentOf(headers.Id, headers.Time, request.Body.Span);
        // A signature of another version is skipped, as the standard says.
        var signatures = headers.Signature.Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Where(static signature => signature.StartsWith(StandardWebhooks.SignaturePrefix, StringComparison.Ordinal)).ToArray();
        var isReadable = true;
        foreach (var secret in secrets) {
            // The secrets of the configuration were read at the start. One that changed since, or that of a source of the application, may be anything,
            // and must not keep the others from being tried.
            if (StandardWebhooks.KeyOf(secret) is not { } key) {
                isReadable = false;
                continue;
            }

            var expected = WebhookSignature.Of(key, content);
            foreach (var signature in signatures)
                if (expected.MatchesBase64(signature.AsSpan(StandardWebhooks.SignaturePrefix.Length)))
                    return new VerifiedWebhook(headers.Id, TypeOf(request.Body.Span), headers.SentAt);
        }

        return isReadable ? null : throw new FormatException("A secret is none of Standard Webhooks (whsec_…).");
    }

    private static Headers? Read(WebhookRequest request) {
        return Read(request, StandardWebhooks.IdHeader, StandardWebhooks.TimeHeader, StandardWebhooks.SignatureHeader)
               ?? Read(request, "svix-id", "svix-timestamp", "svix-signature");
    }

    private static Headers? Read(WebhookRequest request, string idHeader, string timeHeader, string signatureHeader) {
        return request.Header(idHeader) is { Length: > 0 } id
               && request.Header(timeHeader) is { Length: > 0 } time
               && request.Header(signatureHeader) is { Length: > 0 } signature
               && long.TryParse(time, NumberStyles.None, CultureInfo.InvariantCulture, out var seconds)
               && seconds <= DateTimeOffset.MaxValue.ToUnixTimeSeconds()
            ? new Headers(id, time, DateTimeOffset.FromUnixTimeSeconds(seconds), signature)
            : null;
    }

    /// <summary>The member <c>type</c> of the body; empty when it has none, or is no JSON.</summary>
    private static string TypeOf(ReadOnlySpan<byte> body) {
        try {
            var reader = new Utf8JsonReader(body);
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject) return "";

            while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName) {
                var isType = reader.ValueTextEquals("type"u8);
                if (!reader.Read()) break;

                if (isType) return reader.TokenType == JsonTokenType.String ? reader.GetString()! : "";
                reader.Skip();
            }
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException) {
            // The signature holds, so the handler gets the body and decides.
        }

        return "";
    }
}
