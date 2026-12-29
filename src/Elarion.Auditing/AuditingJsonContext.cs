using System.Text.Json;
using System.Text.Json.Serialization;
using Elarion.Abstractions.Auditing;

namespace Elarion.Auditing.PostgreSql;

/// <summary>
/// Source-generated JSON context for the audit payload columns. Storage-only — the canonical
/// (<c>IElarionJsonSerialization</c>) options govern the wire, so a private context keeps the package free of
/// composition-order concerns, and a change of the wire never changes what is stored and sealed.
/// </summary>
[JsonSerializable(typeof(AuditChange[]))]
[JsonSerializable(typeof(Dictionary<string, string>))]
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull, Converters = [typeof(StoredAuditChangeKindConverter)])]
internal sealed partial class AuditingJsonContext : JsonSerializerContext;

/// <summary>The kind of a change as the column holds it: its number, which the statements of applications read.</summary>
internal sealed class StoredAuditChangeKindConverter : JsonConverter<AuditChangeKind> {
    /// <inheritdoc />
    public override AuditChangeKind Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) {
        return reader.TokenType == JsonTokenType.Number
            ? (AuditChangeKind)reader.GetInt32()
            : throw new JsonException("The kind of an audit change is a number.");
    }

    /// <inheritdoc />
    public override void Write(Utf8JsonWriter writer, AuditChangeKind value, JsonSerializerOptions options) {
        writer.WriteNumberValue((int)value);
    }
}
