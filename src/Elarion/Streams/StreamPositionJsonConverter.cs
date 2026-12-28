using System.Text.Json;
using System.Text.Json.Serialization;

namespace Elarion.Streams;

/// <summary>
/// Writes a <see cref="StreamPosition"/> as the text of <see cref="StreamPosition.ToString"/> and reads that text. A reader in
/// JavaScript would round the hub if it were a number, and hand back the position of another one.
/// </summary>
public sealed class StreamPositionJsonConverter : JsonConverter<StreamPosition> {
    /// <inheritdoc />
    public override StreamPosition Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) {
        return reader.TokenType == JsonTokenType.String && StreamPosition.TryParse(reader.GetString(), out var position)
            ? position
            : throw new JsonException("Expected the text of a stream position.");
    }

    /// <inheritdoc />
    public override void Write(Utf8JsonWriter writer, StreamPosition value, JsonSerializerOptions options) {
        writer.WriteStringValue(value.ToString());
    }
}
