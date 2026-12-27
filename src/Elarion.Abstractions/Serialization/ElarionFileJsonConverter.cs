using System.Text.Json;
using System.Text.Json.Serialization;

namespace Elarion.Abstractions.Serialization;

/// <summary>
/// The canonical JSON envelope for <see cref="ElarionFile"/>, used wherever a file payload crosses a JSON
/// surface — a JSON-RPC result or params property, an MCP tool result, an HTTP JSON body, an
/// idempotency/cache replay row: <c>{ "contentType", "fileName"?, "cacheControl"?, "data" (base64) }</c>. The property names
/// are a fixed wire contract (camelCase, like the JSON-RPC envelope itself) and do not follow the host's
/// naming policy; unknown properties are skipped on read.
/// </summary>
public sealed class ElarionFileJsonConverter : JsonConverter<ElarionFile> {
    /// <inheritdoc />
    public override ElarionFile Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) {
        if (reader.TokenType != JsonTokenType.StartObject)
            throw new JsonException("Expected an object for an ElarionFile payload.");

        string? contentType = null;
        string? fileName = null;
        string? cacheControl = null;
        byte[]? data = null;

        // Malformed payloads must throw JsonException (never FormatException/InvalidOperationException) so
        // transports classify them as invalid input (-32602) rather than an internal error.
        while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
            if (reader.ValueTextEquals("contentType"u8)) {
                reader.Read();
                contentType = ReadStringOrNull(ref reader, "contentType");
            }
            else if (reader.ValueTextEquals("fileName"u8)) {
                reader.Read();
                fileName = ReadStringOrNull(ref reader, "fileName");
            }
            else if (reader.ValueTextEquals("cacheControl"u8)) {
                reader.Read();
                cacheControl = ReadStringOrNull(ref reader, "cacheControl");
            }
            else if (reader.ValueTextEquals("data"u8)) {
                reader.Read();
                if (reader.TokenType != JsonTokenType.String || !reader.TryGetBytesFromBase64(out data))
                    throw new JsonException("An ElarionFile 'data' property must be a base64-encoded string.");
            }
            else {
                reader.Read();
                reader.Skip();
            }

        if (contentType is null || contentType.Length == 0)
            throw new JsonException("An ElarionFile payload requires a non-empty 'contentType'.");

        if (data is null) throw new JsonException("An ElarionFile payload requires a base64 'data' property.");

        return new ElarionFile(data, contentType) { FileName = fileName, CacheControl = cacheControl };
    }

    private static string? ReadStringOrNull(ref Utf8JsonReader reader, string propertyName) {
        return reader.TokenType switch {
            JsonTokenType.String => reader.GetString(),
            JsonTokenType.Null => null,
            _ => throw new JsonException($"An ElarionFile '{propertyName}' property must be a string.")
        };
    }

    /// <inheritdoc />
    public override void Write(Utf8JsonWriter writer, ElarionFile value, JsonSerializerOptions options) {
        writer.WriteStartObject();
        writer.WriteString("contentType"u8, value.ContentType);
        if (value.FileName is not null) writer.WriteString("fileName"u8, value.FileName);
        // A replayed response is read back from this envelope, and one that is not to be stored must still say so.
        if (value.CacheControl is not null) writer.WriteString("cacheControl"u8, value.CacheControl);

        writer.WriteBase64String("data"u8, value.Bytes.Span);
        writer.WriteEndObject();
    }
}
