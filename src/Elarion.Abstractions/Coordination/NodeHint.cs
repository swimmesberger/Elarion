using System.Text;

namespace Elarion.Abstractions.Coordination;

/// <summary>A text on a channel (<see cref="INodeHints"/>).</summary>
/// <param name="Channel">The channel.</param>
/// <param name="Text">What changed.</param>
public readonly record struct NodeHint(string Channel, string Text) {
    /// <summary>The longest channel, in bytes.</summary>
    public const int MaxChannelBytes = 63;

    /// <summary>The longest text, in bytes.</summary>
    public const int MaxTextBytes = 7999;

    private static readonly UTF8Encoding Strict = new(false, true);

    /// <summary>
    /// Refuses what a channel cannot carry, whoever carries it, so that a host of one node finds the mistake as well. An
    /// implementation of <see cref="INodeHints"/> calls it before it takes a text.
    /// </summary>
    /// <exception cref="ArgumentException">
    /// The channel or the text is empty or too long, or the text holds a NUL character or half of a surrogate pair.
    /// </exception>
    public static void Check(string channel, string text) {
        CheckChannel(channel);
        ArgumentException.ThrowIfNullOrEmpty(text);
        if (text.Contains('\0', StringComparison.Ordinal))
            throw new ArgumentException("A hint cannot carry a NUL character.", nameof(text));

        int bytes;
        try {
            bytes = Strict.GetByteCount(text);
        }
        catch (EncoderFallbackException failure) {
            throw new ArgumentException("A hint cannot carry half of a surrogate pair.", nameof(text), failure);
        }

        if (bytes > MaxTextBytes)
            throw new ArgumentException($"A hint is at most {MaxTextBytes} bytes, and this one is {bytes}.", nameof(text));
    }

    /// <summary>Refuses the name of a channel that is empty or too long.</summary>
    /// <exception cref="ArgumentException">The channel is empty or longer than <see cref="MaxChannelBytes"/>.</exception>
    public static void CheckChannel(string channel) {
        ArgumentException.ThrowIfNullOrEmpty(channel);
        if (Encoding.UTF8.GetByteCount(channel) > MaxChannelBytes)
            throw new ArgumentException($"The channel of a hint is at most {MaxChannelBytes} bytes.", nameof(channel));
    }
}
