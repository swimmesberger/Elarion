namespace Elarion.Blobs;

/// <summary>The one spelling of a content hash: 64 lower-case hex characters (ADR-0099).</summary>
internal static class ContentSha256 {
    private const int HexLength = 64;

    /// <summary>The lower-case form of <paramref name="value"/>, or <see langword="null"/> when there is none.</summary>
    /// <exception cref="ArgumentException"><paramref name="value"/> is not 64 hexadecimal characters.</exception>
    public static string? Normalize(string? value, string parameterName) {
        if (value is null) return null;
        if (value.Length != HexLength || !value.All(char.IsAsciiHexDigit))
            throw new ArgumentException("An expected SHA-256 is written as 64 hexadecimal characters.", parameterName);

        return value.ToLowerInvariant();
    }
}
