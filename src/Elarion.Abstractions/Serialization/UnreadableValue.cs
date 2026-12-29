using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace Elarion.Abstractions.Serialization;

/// <summary>
/// Says of a stored value that could not be read which type and which member it was, without anything of the value (spec 0161,
/// FR-016). The message of an exception may quote the value and its path the keys of a dictionary, so neither is said: of the
/// path only what the type itself declares.
/// </summary>
internal static class UnreadableValue {
    public static string Describe(Exception error, Type? type, JsonSerializerOptions? options) {
        if (type is null) return "What is stored cannot be read by this build.";

        var text = new StringBuilder($"Cannot be read as '{type.FullName ?? type.Name}'");
        // The code of the type refused it, mostly a constructor.
        if (JsonErrorOf(error) is not { } json) return text.Append($", which throws {error.GetType().FullName}.").ToString();

        if (json.Path is not { } path || options is null) return text.Append('.').ToString();

        var (known, at) = Walk(path, type, options);
        if (known != "$") text.Append($" at '{known}'");
        if (at is not null && json.Message.Contains("missing required properties", StringComparison.Ordinal)) {
            // Only names the type has, whatever else the message says.
            var missing = at.Properties.Where(property => property.IsRequired && json.Message.Contains($"'{property.Name}'", StringComparison.Ordinal))
                .Select(static property => $"'{property.Name}'").ToArray();
            if (missing.Length > 0) text.Append($", because it lacks {string.Join(", ", missing)}");
        }

        return text.Append('.').ToString();
    }

    private static JsonException? JsonErrorOf(Exception error) {
        for (var at = error; at is not null; at = at.InnerException)
            if (at is JsonException json) return json;

        return null;
    }

    // As far as the type declares the way: an index as [], the key of a dictionary as *, and an end where a member is unknown.
    private static (string Path, JsonTypeInfo? At) Walk(string path, Type type, JsonSerializerOptions options) {
        var known = new StringBuilder("$");
        var at = InfoOf(type, options);
        for (var index = 1; index < path.Length && at is not null;) {
            if (Next(path, ref index, out var member) is false) break;

            switch (at.Kind) {
                case JsonTypeInfoKind.Object when member is not null && Member(at, member, options) is { } property:
                    known.Append('.').Append(property.Name);
                    at = InfoOf(property.PropertyType, options);
                    break;
                case JsonTypeInfoKind.Dictionary when member is not null && at.ElementType is { } value:
                    known.Append(".*");
                    at = InfoOf(value, options);
                    break;
                case JsonTypeInfoKind.Enumerable when member is null && at.ElementType is { } element:
                    known.Append("[]");
                    at = InfoOf(element, options);
                    break;
                default:
                    return (known.ToString(), null);
            }
        }

        return (known.ToString(), at);
    }

    // One step of a path as System.Text.Json writes it: .name, ['name'] or [3].
    private static bool Next(string path, ref int index, out string? member) {
        member = null;
        var quoted = string.CompareOrdinal(path, index, "['", 0, 2) == 0;
        var start = quoted ? index + 2 : index + 1;
        var end = path[index] == '.' ? path.IndexOfAny(['.', '['], start) : path.IndexOf(quoted ? "']" : "]", start, StringComparison.Ordinal);
        if (end < 0) {
            if (path[index] != '.') return false;

            end = path.Length;
        }

        if (quoted || path[index] == '.') member = path[start..end];
        index = path[index] == '.' ? end : end + (quoted ? 2 : 1);
        return true;
    }

    private static JsonPropertyInfo? Member(JsonTypeInfo at, string name, JsonSerializerOptions options) {
        // A case of a union has members its base has not.
        return at.Properties.FirstOrDefault(property => string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
               ?? at.PolymorphismOptions?.DerivedTypes.Where(derived => derived.DerivedType != at.Type)
                   .Select(derived => InfoOf(derived.DerivedType, options)?.Properties
                       .FirstOrDefault(property => string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase)))
                   .FirstOrDefault(static property => property is not null);
    }

    private static JsonTypeInfo? InfoOf(Type type, JsonSerializerOptions options) {
        return options.TryGetTypeInfo(Nullable.GetUnderlyingType(type) ?? type, out var info) ? info : null;
    }
}
