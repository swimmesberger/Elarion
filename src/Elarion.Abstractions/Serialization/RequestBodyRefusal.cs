using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace Elarion.Abstractions.Serialization;

/// <summary>
/// Says which members of a request body the canonical serializer refused, and why (ADR-0130): the member paths in the
/// notation of <see cref="ValidationErrorData.FieldErrors"/>, so a caller reads a refused body like a failed
/// validation. A transport calls <see cref="Describe"/> with the body it could not read and the
/// <see cref="JsonException"/> it caught.
/// </summary>
/// <remarks>
/// The answer comes from the body and the request type's JSON metadata, not from the exception's message, which names
/// CLR types and is not a contract. Missing required members and <c>null</c> for members that do not admit it are
/// found by comparing the two; everything else the serializer refused (a wrong JSON type, an unknown or undeclared enum
/// value, a malformed id or date) is reported at the path the exception carries.
/// </remarks>
public static class RequestBodyRefusal {
    /// <summary>The message for a member that must be sent and is missing.</summary>
    public const string Required = "A value is required.";

    /// <summary>The message for a member that was sent as <c>null</c> and does not admit it.</summary>
    public const string NullNotAllowed = "Null is not allowed.";

    /// <summary>The message for a value the member's type cannot hold.</summary>
    public const string InvalidValue = "The value is not valid for this member.";

    // A body nests as deep as its JSON; the bound keeps a hostile body from costing more than its parse did.
    private const int MaxDepth = 32;
    private const int MaxReported = 20;

    /// <summary>
    /// Describes why <paramref name="body"/> could not be read as the type of <paramref name="typeInfo"/>.
    /// </summary>
    /// <param name="body">The request body (JSON-RPC <c>params</c>, MCP tool arguments); absent counts as <c>{}</c>.</param>
    /// <param name="typeInfo">The request type's metadata from the canonical options.</param>
    /// <param name="exception">What the serializer threw.</param>
    /// <returns>
    /// The refused members keyed by path (<c>items[0].kind</c>), each with one of <see cref="Required"/>,
    /// <see cref="NullNotAllowed"/> and <see cref="InvalidValue"/>; the empty key when no member can be named.
    /// </returns>
    public static ValidationErrorData Describe(JsonElement? body, JsonTypeInfo typeInfo, JsonException exception) {
        ArgumentNullException.ThrowIfNull(typeInfo);
        ArgumentNullException.ThrowIfNull(exception);

        var found = new SortedDictionary<string, string[]>(StringComparer.Ordinal);
        if (body is { ValueKind: not JsonValueKind.Undefined } present)
            Walk(present, typeInfo, "", 0, found);
        else
            MissingMembers(default, typeInfo, "", found);

        if (found.Count == 0) found[PathOf(exception)] = [InvalidValue];

        return new ValidationErrorData { Errors = ValidationErrorData.Flatten(found), FieldErrors = found };
    }

    /// <summary>One line for the error's message: the refused members with their reasons.</summary>
    /// <param name="refusal">The result of <see cref="Describe"/>.</param>
    public static string Summarize(ValidationErrorData refusal) {
        ArgumentNullException.ThrowIfNull(refusal);
        if (refusal.FieldErrors is not { Count: > 0 } fields) return "Invalid params";

        var parts = new List<string>(fields.Count);
        foreach (var (path, messages) in fields)
            parts.Add(path.Length == 0 ? messages[0] : $"{path}: {messages[0]}");

        return "Invalid params: " + string.Join(" ", parts);
    }

    private static void Walk(
        JsonElement element, JsonTypeInfo typeInfo, string path, int depth, SortedDictionary<string, string[]> found) {
        if (depth > MaxDepth || found.Count >= MaxReported) return;

        switch (typeInfo.Kind) {
            case JsonTypeInfoKind.Object when element.ValueKind == JsonValueKind.Object:
                MissingMembers(element, typeInfo, path, found);
                foreach (var member in element.EnumerateObject()) {
                    if (Find(typeInfo, member.Name) is not { } property) continue;

                    var memberPath = path.Length == 0 ? property.Name : $"{path}.{property.Name}";
                    if (member.Value.ValueKind == JsonValueKind.Null) {
                        if (!property.IsSetNullable) found.TryAdd(memberPath, [NullNotAllowed]);
                    }
                    else if (TypeInfoOf(typeInfo.Options, property.PropertyType) is { } memberInfo) {
                        Walk(member.Value, memberInfo, memberPath, depth + 1, found);
                    }
                }

                break;
            case JsonTypeInfoKind.Enumerable when element.ValueKind == JsonValueKind.Array:
                if (typeInfo.ElementType is not { } itemType || TypeInfoOf(typeInfo.Options, itemType) is not { } itemInfo)
                    return;

                var index = 0;
                foreach (var item in element.EnumerateArray()) {
                    if (item.ValueKind is JsonValueKind.Object or JsonValueKind.Array)
                        Walk(item, itemInfo, $"{path}[{index}]", depth + 1, found);
                    index++;
                }

                break;
            case JsonTypeInfoKind.Dictionary when element.ValueKind == JsonValueKind.Object:
                if (typeInfo.ElementType is not { } valueType || TypeInfoOf(typeInfo.Options, valueType) is not { } valueInfo)
                    return;

                foreach (var entry in element.EnumerateObject())
                    if (entry.Value.ValueKind is JsonValueKind.Object or JsonValueKind.Array)
                        Walk(entry.Value, valueInfo, path.Length == 0 ? entry.Name : $"{path}.{entry.Name}", depth + 1, found);

                break;
        }
    }

    private static void MissingMembers(
        JsonElement element, JsonTypeInfo typeInfo, string path, SortedDictionary<string, string[]> found) {
        if (typeInfo.Kind != JsonTypeInfoKind.Object) return;

        foreach (var property in typeInfo.Properties) {
            if (!property.IsRequired || Has(element, property.Name, typeInfo.Options)) continue;

            found.TryAdd(path.Length == 0 ? property.Name : $"{path}.{property.Name}", [Required]);
        }
    }

    private static bool Has(JsonElement element, string name, JsonSerializerOptions options) {
        if (element.ValueKind != JsonValueKind.Object) return false;
        if (element.TryGetProperty(name, out _)) return true;
        if (!options.PropertyNameCaseInsensitive) return false;

        foreach (var member in element.EnumerateObject())
            if (string.Equals(member.Name, name, StringComparison.OrdinalIgnoreCase))
                return true;

        return false;
    }

    private static JsonPropertyInfo? Find(JsonTypeInfo typeInfo, string name) {
        var comparison = typeInfo.Options.PropertyNameCaseInsensitive
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        foreach (var property in typeInfo.Properties)
            if (string.Equals(property.Name, name, comparison))
                return property;

        return null;
    }

    // Metadata the canonical chain does not hold (a type no context lists) ends the walk at that member.
    private static JsonTypeInfo? TypeInfoOf(JsonSerializerOptions options, Type type) {
        return options.TryGetTypeInfo(type, out var typeInfo) ? typeInfo : null;
    }

    // "$.items[0].kind" → "items[0].kind"; a member an enum check refused is appended to the path of its object.
    private static string PathOf(JsonException exception) {
        var path = exception.Path ?? "";
        if (path.StartsWith('$')) path = path[1..];
        if (path.StartsWith('.')) path = path[1..];

        if (exception.Data[WireEnums.MemberKey] is not string member) return path;
        if (path.Length == 0) return member;

        return path.EndsWith($".{member}", StringComparison.Ordinal) || path == member ? path : $"{path}.{member}";
    }
}
