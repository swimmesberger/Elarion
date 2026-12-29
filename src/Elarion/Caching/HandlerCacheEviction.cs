using System.Text;
using System.Text.Json;
using Elarion.Abstractions.Coordination;

namespace Elarion.Caching;

/// <summary>The hint that makes every node drop the results of some tags: a JSON array of the physical tags.</summary>
internal static class HandlerCacheEviction {
    /// <summary>The channel the evictions are on.</summary>
    public const string Channel = "elarion_cache";

    /// <summary>The texts that evict <paramref name="tags"/>, mostly one.</summary>
    public static IEnumerable<string> Write(IReadOnlyList<string> tags) {
        var text = new StringBuilder("[");
        foreach (var tag in tags) {
            // Encoded it is ASCII, so its length is its bytes, and it has no character a channel refuses.
            var value = JsonEncodedText.Encode(tag).Value;
            if (text.Length > 1 && text.Length + value.Length + 4 > NodeHint.MaxTextBytes) {
                yield return text.Append(']').ToString();
                text.Clear().Append('[');
            }

            if (text.Length > 1) text.Append(',');
            text.Append('"').Append(value).Append('"');
        }

        yield return text.Append(']').ToString();
    }

    /// <summary>The tags of a text, or <see langword="null"/> when this build cannot read it.</summary>
    public static string[]? Read(string text) {
        try {
            using var document = JsonDocument.Parse(text);
            if (document.RootElement.ValueKind != JsonValueKind.Array) return null;

            var tags = new string[document.RootElement.GetArrayLength()];
            var index = 0;
            foreach (var tag in document.RootElement.EnumerateArray()) {
                if (tag.ValueKind != JsonValueKind.String) return null;

                tags[index++] = tag.GetString()!;
            }

            return tags;
        }
        catch (JsonException) {
            return null;
        }
    }
}
