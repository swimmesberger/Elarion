using System.Buffers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace Elarion.Jobs;

/// <summary>
/// The command of the job that hands one published integration event to one consumer (spec 0104, FR-001): the event, the
/// id every delivery of the publish shares, and its correlation id.
/// </summary>
/// <remarks>
/// It is stored as <c>{"messageId":…,"correlationId":…,"event":{…}}</c>, written and read by hand, so only the event needs
/// JSON metadata and the path needs no reflection.
/// </remarks>
internal sealed class EventDelivery(object @event, Guid messageId, Guid correlationId) {
    private const string MessageIdName = "messageId";
    private const string CorrelationIdName = "correlationId";
    private const string EventName = "event";

    /// <summary>The published event.</summary>
    public object Event { get; } = @event;

    /// <summary>The id of the message, the same for every consumer and every attempt.</summary>
    public Guid MessageId { get; } = messageId;

    /// <summary>The correlation id of the publish.</summary>
    public Guid CorrelationId { get; } = correlationId;

    /// <summary>Writes the delivery as the JSON the store keeps, with the event as <paramref name="eventType"/>.</summary>
    public string Serialize(Type eventType, JsonSerializerOptions options) {
        var buffer = new ArrayBufferWriter<byte>(256);
        using (var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions { Encoder = options.Encoder })) {
            writer.WriteStartObject();
            writer.WriteString(MessageIdName, MessageId);
            writer.WriteString(CorrelationIdName, CorrelationId);
            writer.WritePropertyName(EventName);
            JsonSerializer.Serialize(writer, Event, options.GetTypeInfo(eventType));
            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    /// <summary>Reads a stored delivery back.</summary>
    /// <exception cref="JsonException">The JSON is not a delivery of an <paramref name="eventType"/>.</exception>
    public static EventDelivery Deserialize(string json, Type eventType, JsonSerializerOptions options) {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object
            || !root.TryGetProperty(EventName, out var stored)
            || !root.TryGetProperty(MessageIdName, out var message) || !message.TryGetGuid(out var messageId)
            || !root.TryGetProperty(CorrelationIdName, out var correlation) || !correlation.TryGetGuid(out var correlationId))
            throw new JsonException("The stored command is not the delivery of an event.");

        JsonTypeInfo typeInfo = options.GetTypeInfo(eventType);
        return stored.Deserialize(typeInfo) is { } read
            ? new EventDelivery(read, messageId, correlationId)
            : throw new JsonException($"The stored event of type '{eventType.FullName}' is null.");
    }
}
