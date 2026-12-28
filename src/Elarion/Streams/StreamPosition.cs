using System.Globalization;
using System.Text.Json.Serialization;

namespace Elarion.Streams;

/// <summary>
/// Where an element is in the stream of one <see cref="StreamHub{T}"/>: the hub and the number the hub gave the
/// element. Every hub counts from 1, also the one another node has for the same key and the one a restarted process
/// makes, so a number alone would say nothing to them (ADR-0309).
/// </summary>
/// <remarks>
/// A reader keeps the position as it is and hands it back: as the <c>id:</c> of a Server-Sent Event, which a browser
/// sends again by itself, or in <see cref="StreamSubscribeOptions.ResumeAfter"/>. Two positions with a different
/// <see cref="Hub"/> are positions in different streams, and their numbers cannot be compared. In JSON a position is its
/// text, because JavaScript cannot hold the hub as a number.
/// </remarks>
/// <param name="Hub">The hub that numbered the element. Random, and never <c>0</c>.</param>
/// <param name="Sequence">The number of the element in that hub, from 1; <c>0</c> is the place before the first.</param>
[JsonConverter(typeof(StreamPositionJsonConverter))]
public readonly record struct StreamPosition(ulong Hub, long Sequence) {
    private const int HubDigits = 16;

    /// <summary>The text form, which <see cref="TryParse"/> reads: 16 hexadecimal digits, a hyphen and the number.</summary>
    public override string ToString() {
        return string.Create(CultureInfo.InvariantCulture, $"{Hub:x16}-{Sequence}");
    }

    /// <summary>Reads the text form.</summary>
    /// <param name="text">The text, as <see cref="ToString"/> wrote it.</param>
    /// <param name="position">The position; the default when the text is none.</param>
    /// <returns>Whether the text is a position.</returns>
    public static bool TryParse(string? text, out StreamPosition position) {
        position = default;
        if (text is null || text.Length <= HubDigits || text[HubDigits] != '-') return false;
        if (!ulong.TryParse(text.AsSpan(0, HubDigits), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var hub)
            || !long.TryParse(text.AsSpan(HubDigits + 1), NumberStyles.None, CultureInfo.InvariantCulture, out var sequence))
            return false;

        position = new StreamPosition(hub, sequence);
        return true;
    }
}
