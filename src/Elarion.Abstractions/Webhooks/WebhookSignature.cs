using System.Buffers;
using System.Security.Cryptography;

namespace Elarion.Abstractions.Webhooks;

/// <summary>
/// Compares a signature that is an HMAC with SHA-256, for an <see cref="IWebhookScheme"/>: in constant time, so the answer does not say how
/// much of a guess was right, and false for text that is no signature.
/// </summary>
public static class WebhookSignature {
    /// <summary>Whether <paramref name="signature"/>, in hexadecimal digits, is the one of <paramref name="content"/>.</summary>
    /// <param name="key">The secret, as the bytes the sender signs with.</param>
    /// <param name="content">The bytes that are signed.</param>
    /// <param name="signature">The signature the sender sent, without anything before it.</param>
    public static bool MatchesHex(ReadOnlySpan<byte> key, ReadOnlySpan<byte> content, ReadOnlySpan<char> signature) {
        Span<byte> sent = stackalloc byte[HMACSHA256.HashSizeInBytes];
        return signature.Length == 2 * HMACSHA256.HashSizeInBytes
               && Convert.FromHexString(signature, sent, out _, out var written) == OperationStatus.Done
               && written == sent.Length
               && Matches(key, content, sent);
    }

    /// <summary>Whether <paramref name="signature"/>, in base64, is the one of <paramref name="content"/>.</summary>
    /// <param name="key">The secret, as the bytes the sender signs with.</param>
    /// <param name="content">The bytes that are signed.</param>
    /// <param name="signature">The signature the sender sent, without anything before it.</param>
    public static bool MatchesBase64(ReadOnlySpan<byte> key, ReadOnlySpan<byte> content, ReadOnlySpan<char> signature) {
        Span<byte> sent = stackalloc byte[HMACSHA256.HashSizeInBytes];
        return Convert.TryFromBase64Chars(signature, sent, out var written) && written == sent.Length && Matches(key, content, sent);
    }

    private static bool Matches(ReadOnlySpan<byte> key, ReadOnlySpan<byte> content, ReadOnlySpan<byte> sent) {
        Span<byte> expected = stackalloc byte[HMACSHA256.HashSizeInBytes];
        HMACSHA256.HashData(key, content, expected);
        return CryptographicOperations.FixedTimeEquals(expected, sent);
    }
}
