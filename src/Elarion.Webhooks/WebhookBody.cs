using System.Buffers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace Elarion.Webhooks;

/// <summary>What is sent: <c>{"type":…,"timestamp":…,"data":…}</c>, written once and sent as it is in every attempt and replay (FR-005).</summary>
internal static class WebhookBody {
    /// <summary>What a receiver takes without a setting of its own.</summary>
    public const int MaxBytes = 64 * 1024;

    /// <param name="type">The name of the event type.</param>
    /// <param name="at">When it was published.</param>
    /// <param name="data">The event, or <see langword="null"/> for one without data.</param>
    /// <param name="json">The JSON contract of the event, from the application's own options.</param>
    public static string Write(string type, DateTimeOffset at, object? data, JsonTypeInfo? json) {
        var buffer = new ArrayBufferWriter<byte>(256);
        using (var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions { Encoder = json?.Options.Encoder })) {
            writer.WriteStartObject();
            writer.WriteString("type", type);
            // As a DateTime in UTC it ends in Z, which more parsers read than +00:00.
            writer.WriteString("timestamp", at.UtcDateTime);
            writer.WritePropertyName("data");
            if (data is null || json is null) {
                writer.WriteStartObject();
                writer.WriteEndObject();
            }
            else JsonSerializer.Serialize(writer, data, json);

            writer.WriteEndObject();
        }

        if (buffer.WrittenCount > MaxBytes)
            throw new InvalidOperationException(
                $"The webhook event '{type}' has {buffer.WrittenCount:N0} bytes, and a body has at most {MaxBytes:N0}. Send the ids, and let the receiver "
                + "ask for the rest.");

        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }
}
