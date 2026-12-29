using System.Buffers;
using System.Text;
using System.Text.Json;
using Elarion.Abstractions.Messaging;
using Elarion.Abstractions.Serialization;
using Elarion.Queues;

namespace Elarion.Messaging.Journals;

/// <summary>
/// The delivery of one event to one consumer: the request the queue dispatches, and the consumer's
/// <see cref="IEventContext"/>. It is untyped; a consumer that declares an <see cref="IEventContext{TEvent}"/> gets the typed
/// view the generated registration takes.
/// </summary>
/// <remarks>
/// Stored as <c>{"id":…,"event":{…}}</c>, written and read by hand, so only the event needs JSON metadata. The event is
/// repeated: the journal may drop the entry before the last retry.
/// </remarks>
internal sealed class EventDelivery(object @event, Guid entryId) : IRequestEnvelope, IEventContext {
    private const string IdName = "id";
    private const string EventName = "event";

    /// <summary>The published event.</summary>
    public object Event => @event;

    /// <inheritdoc />
    object IRequestEnvelope.Request => @event;

    /// <inheritdoc />
    object IEventContext.Message => @event;

    /// <inheritdoc />
    public Guid CorrelationId => entryId;

    /// <inheritdoc />
    public Guid? MessageId => entryId;

    /// <inheritdoc />
    public EventPlane Plane => EventPlane.Integration;

    /// <summary>The body of the message for the entry's JSON.</summary>
    public static string Write(Guid entryId, string body) {
        var buffer = new ArrayBufferWriter<byte>(body.Length + 64);
        using (var json = new Utf8JsonWriter(buffer)) {
            json.WriteStartObject();
            json.WriteString(IdName, entryId);
            json.WritePropertyName(EventName);
            json.WriteRawValue(body, true); // The serializer wrote it.
            json.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    /// <exception cref="JsonException">The body is not a delivery.</exception>
    /// <exception cref="UnreadablePayloadException">This build cannot read the event.</exception>
    public static EventDelivery Read(string body, StoredEvent type, JsonSerializerOptions options) {
        using var json = JsonDocument.Parse(body);
        var root = json.RootElement;
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty(EventName, out var stored)
                                                   || !root.TryGetProperty(IdName, out var id) || !id.TryGetGuid(out var entryId))
            throw new JsonException("The stored message is not the delivery of an event.");

        return new EventDelivery(type.Read(stored.GetRawText(), options), entryId);
    }
}
