using System.Globalization;
using System.Text.Json.Nodes;

namespace Elarion.Schema.Contracts;

/// <summary>
/// A JSON Schema node reduced to what the comparison asks: references followed, <c>null</c> taken out of types, values and
/// alternatives into <see cref="Nullable"/>, and a list of alternatives with one entry replaced by that entry. The
/// operation schema and an OpenAPI document say the same thing in different ways, and both end here.
/// </summary>
internal sealed class SchemaShape {
    private static readonly JsonObject Anything = [];

    /// <summary>The node after its references, with the parts of an <c>allOf</c> put together.</summary>
    public required JsonObject Node { get; init; }

    /// <summary>The node as the document holds it: the same object for the same place, so a pair can be remembered.</summary>
    public required JsonObject Source { get; init; }

    /// <summary>Whether <c>null</c> is allowed.</summary>
    public required bool Nullable { get; init; }

    /// <summary>The JSON types without <c>null</c>, in ordinal order; empty when the schema allows any.</summary>
    public required IReadOnlyList<string> Types { get; init; }

    /// <summary>The allowed values without <c>null</c>; <see langword="null"/> when the schema lists none.</summary>
    public IReadOnlyList<JsonNode>? Values { get; init; }

    /// <summary>The cases of a union; <see langword="null"/> for any other schema.</summary>
    public IReadOnlyList<SchemaShape>? Cases { get; init; }

    public JsonObject? Properties => Node["properties"] as JsonObject;

    /// <summary>The names a list keyword of the object holds, such as <c>required</c>.</summary>
    public HashSet<string> Names(string keyword) {
        return Node[keyword] is JsonArray names
            ? names.Select(static name => Text(name)).OfType<string>().ToHashSet(StringComparer.Ordinal)
            : [];
    }

    /// <summary>The value one case of a union always has in the member, or <see langword="null"/>.</summary>
    public string? ConstantOf(string member, JsonNode root) {
        return Properties?[member] is { } property && Of(property, root).Values is [var value] ? Text(value) ?? value.ToJsonString() : null;
    }

    /// <summary>Reads the schema at <paramref name="node"/> of the document <paramref name="root"/>.</summary>
    public static SchemaShape Of(JsonNode? node, JsonNode root) {
        var nullable = false;
        for (var hops = 0; hops < 64; hops++) {
            var current = Follow(node, root);
            // Alternatives: an object may sit in anyOf, or, in OpenAPI, in oneOf; allOf of one schema is that schema.
            if ((current["anyOf"] ?? current["oneOf"]) is JsonArray { Count: > 0 } alternatives) {
                var cases = new List<JsonNode>();
                foreach (var alternative in alternatives)
                    if (IsNull(alternative)) nullable = true;
                    else if (alternative is not null) cases.Add(alternative);
                nullable |= AllowsNull(current);

                if (cases is [var single]) {
                    node = single;
                    continue;
                }

                var shapes = cases.ConvertAll(entry => Of(entry, root));
                return new SchemaShape {
                    Node = current,
                    Source = current,
                    Nullable = nullable || shapes.Any(static shape => shape.Nullable),
                    Types = [.. shapes.SelectMany(static shape => shape.Types).Distinct().Order(StringComparer.Ordinal)],
                    Cases = shapes
                };
            }

            if (current["allOf"] is JsonArray { Count: 1 } all && all[0] is { } only) {
                node = only;
                continue;
            }

            var source = current;
            if (current["allOf"] is JsonArray { Count: > 1 } parts) current = Join(current, parts, root);
            var values = ValuesOf(current);
            return new SchemaShape {
                Node = current,
                Source = source,
                Nullable = nullable || AllowsNull(current),
                Types = TypesOf(current, values),
                Values = values
            };
        }

        return new SchemaShape { Node = Anything, Source = Anything, Nullable = true, Types = [] };
    }

    /// <summary>A string node's text, or <see langword="null"/>.</summary>
    public static string? Text(JsonNode? node) {
        return node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;
    }

    /// <summary>Whether a member of the object is <see langword="true"/>.</summary>
    public static bool Is(JsonObject node, string flag) {
        return node[flag] is JsonValue value && value.TryGetValue<bool>(out var set) && set;
    }

    /// <summary>
    /// The object at the end of a chain of local references; a schema of true, or an unknown reference, allows anything and is
    /// an empty object.
    /// </summary>
    public static JsonObject Follow(JsonNode? node, JsonNode root) {
        for (var hops = 0; hops < 32 && node is JsonObject schema; hops++) {
            if (Text(schema["$ref"]) is not { } pointer || !pointer.StartsWith('#')) return schema;

            node = root;
            foreach (var segment in pointer.Length > 1 ? pointer[2..].Split('/') : []) {
                var name = segment.Replace("~1", "/", StringComparison.Ordinal).Replace("~0", "~", StringComparison.Ordinal);
                node = node switch {
                    JsonObject child => child[name],
                    JsonArray array when int.TryParse(name, NumberStyles.None, CultureInfo.InvariantCulture, out var index)
                                         && index < array.Count => array[index],
                    _ => null
                };
            }
        }

        return Anything;
    }

    // The parts of an allOf hold together: their members and what they require are one object, and a later part says more
    // about a member than an earlier one.
    private static JsonObject Join(JsonObject schema, JsonArray parts, JsonNode root) {
        var joined = new JsonObject();
        var properties = new JsonObject();
        var required = new JsonArray();
        foreach (var part in parts.Append(schema).Select(part => Follow(part, root)))
            foreach (var (keyword, value) in part)
                switch (keyword) {
                    case "allOf":
                        break;
                    case "properties":
                        foreach (var (name, member) in value as JsonObject ?? []) properties[name] = member?.DeepClone();
                        break;
                    case "required":
                        foreach (var name in value as JsonArray ?? []) required.Add(name?.DeepClone());
                        break;
                    default:
                        joined[keyword] = value?.DeepClone();
                        break;
                }

        if (properties.Count > 0) joined["properties"] = properties;
        if (required.Count > 0) joined["required"] = required;
        return joined;
    }

    private static bool IsNull(JsonNode? alternative) {
        return alternative is JsonObject schema && Text(schema["type"]) == "null";
    }

    private static bool AllowsNull(JsonObject schema) {
        return (schema["type"] is JsonArray types && types.Any(static type => Text(type) == "null"))
               || Text(schema["type"]) == "null"
               || (schema["enum"] is JsonArray values && values.Any(static value => value is null))
               || (schema["nullable"] is JsonValue flag && flag.TryGetValue<bool>(out var set) && set)
               || schema.Count == 0;
    }

    private static List<JsonNode>? ValuesOf(JsonObject schema) {
        if (schema["const"] is { } constant) return [constant];

        return (schema["enum"] ?? schema[OperationSchemaExporter.EnumNumbersKeyword]) is JsonArray values ? [.. values.OfType<JsonNode>()] : null;
    }

    // The declared types; a schema without them says its type by its members or its values, as the exporter writes the
    // case of a union and an enum.
    private static string[] TypesOf(JsonObject schema, List<JsonNode>? values) {
        var declared = schema["type"] switch {
            JsonArray types => types.Select(Text).OfType<string>(),
            JsonValue => [Text(schema["type"]) ?? ""],
            _ when values is not null => values.Select(static value => value.GetValueKind() switch {
                System.Text.Json.JsonValueKind.String => "string",
                System.Text.Json.JsonValueKind.Number => "number",
                System.Text.Json.JsonValueKind.True or System.Text.Json.JsonValueKind.False => "boolean",
                _ => "object"
            }),
            _ when schema.ContainsKey("properties") || schema.ContainsKey("additionalProperties") => ["object"],
            _ when schema.ContainsKey("items") => ["array"],
            _ => []
        };
        return [.. declared.Where(static type => type is not ("null" or "")).Distinct().Order(StringComparer.Ordinal)];
    }
}
