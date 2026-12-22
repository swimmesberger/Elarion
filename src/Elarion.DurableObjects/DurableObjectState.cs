using System.Buffers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace Elarion.DurableObjects;

/// <summary>
/// The state of an object as its row keeps it (spec 0074, FR-019 to FR-021): read with the state's JSON metadata, written
/// back with the top-level members this version of the code does not know, and at most 1 MB.
/// </summary>
internal static class DurableObjectState {
    /// <summary>The largest state a row keeps, in UTF-8 bytes: 1 MB.</summary>
    public const int MaxBytes = 1024 * 1024;

    /// <summary>Reads the stored <paramref name="text"/>; <see langword="null"/> for an object without a state.</summary>
    /// <exception cref="InvalidOperationException">The text is not a state of this code; the message names the object and key.</exception>
    public static TState? Read<TState>(string? text, JsonTypeInfo<TState> info, string name, string key)
        where TState : class {
        if (text is null) return null;

        try {
            return JsonSerializer.Deserialize(text, info)
                   ?? throw new JsonException("The stored state is the JSON null.");
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException or InvalidOperationException) {
            throw new InvalidOperationException(
                $"The durable object '{name}' with key '{key}' holds a state this code cannot read as "
                + $"'{typeof(TState).FullName}': {ex.Message} The object is left as it is; change the state type so it reads "
                + "the stored state, or repair the row.", ex);
        }
    }

    /// <summary>
    /// The text to store for <paramref name="state"/>: its JSON, followed by the top-level members of
    /// <paramref name="stored"/> that the state type does not know (FR-019), so a node with an older version of the code
    /// keeps what a newer one added.
    /// </summary>
    /// <exception cref="InvalidOperationException">The text is larger than <see cref="MaxBytes"/> (FR-021).</exception>
    public static string Write<TState>(TState state, string? stored, JsonTypeInfo<TState> info, string name, string key)
        where TState : class {
        var written = JsonSerializer.Serialize(state, info);
        var text = stored is null ? written : KeepUnknown(written, stored, info);
        var bytes = Encoding.UTF8.GetByteCount(text);
        if (bytes > MaxBytes)
            throw new InvalidOperationException(
                $"The state of the durable object '{name}' with key '{key}' would take {bytes} bytes, more than the limit "
                + $"of {MaxBytes} bytes (1 MB). An object keeps a small state that one call reads and writes as a whole; "
                + "data that grows with use belongs in a table of its own, which the object's methods can write in the same "
                + "transaction.");

        return text;
    }

    /// <summary>
    /// <paramref name="written"/> with the members of <paramref name="stored"/> appended that neither the state type, nor
    /// a type derived from it that its metadata names, nor <paramref name="written"/> has; <paramref name="written"/>
    /// itself when there are none.
    /// </summary>
    internal static string KeepUnknown<TState>(string written, string stored, JsonTypeInfo<TState> info) {
        using var old = Parse(stored);
        if (old?.RootElement.ValueKind != JsonValueKind.Object) return written;

        var known = KnownMembers(info);
        if (known is null) return written;

        var comparer = info.Options.PropertyNameCaseInsensitive ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        using var current = JsonDocument.Parse(written);
        if (current.RootElement.ValueKind != JsonValueKind.Object) return written;

        HashSet<string>? present = null;
        List<JsonProperty>? unknown = null;
        foreach (var member in old.RootElement.EnumerateObject()) {
            if (known.Contains(member.Name)) continue;

            present ??= Names(current.RootElement, comparer);
            if (present.Contains(member.Name)) continue;

            (unknown ??= []).Add(member);
        }

        if (unknown is null) return written;

        var buffer = new ArrayBufferWriter<byte>(written.Length + stored.Length);
        using (var writer = new Utf8JsonWriter(buffer)) {
            writer.WriteStartObject();
            foreach (var member in current.RootElement.EnumerateObject()) member.WriteTo(writer);
            foreach (var member in unknown) member.WriteTo(writer);
            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    // The top-level member names the state type reads, with the discriminator and the members of every derived type its
    // metadata names. Null when the type keeps unknown members itself ([JsonExtensionData]): what it read, it writes.
    private static HashSet<string>? KnownMembers(JsonTypeInfo info) {
        var comparer = info.Options.PropertyNameCaseInsensitive ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var known = new HashSet<string>(comparer);
        if (!AddMembers(info, known)) return null;

        if (info.PolymorphismOptions is { } polymorphism) {
            known.Add(polymorphism.TypeDiscriminatorPropertyName);
            foreach (var derived in polymorphism.DerivedTypes)
                if (!AddMembers(info.Options.GetTypeInfo(derived.DerivedType), known))
                    return null;
        }

        return known;
    }

    private static bool AddMembers(JsonTypeInfo info, HashSet<string> known) {
        if (info.Kind != JsonTypeInfoKind.Object) return true;

        foreach (var property in info.Properties) {
            if (property.IsExtensionData) return false;

            known.Add(property.Name);
        }

        return true;
    }

    private static HashSet<string> Names(JsonElement element, StringComparer comparer) {
        var names = new HashSet<string>(comparer);
        foreach (var member in element.EnumerateObject()) names.Add(member.Name);
        return names;
    }

    // The stored text was read as a state before the call, so it parses; a text that does not leaves nothing to keep.
    private static JsonDocument? Parse(string text) {
        try {
            return JsonDocument.Parse(text);
        }
        catch (JsonException) {
            return null;
        }
    }
}
