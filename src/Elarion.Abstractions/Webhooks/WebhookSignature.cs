using System.Buffers;
using System.Security.Cryptography;

namespace Elarion.Abstractions.Webhooks;

/// <summary>
/// The signature a webhook should have when it is an HMAC with SHA-256, for an <see cref="IWebhookScheme"/>. It compares in constant time, so
/// the answer does not say how much of a guess was right, and text that is no signature is only not the right one.
/// </summary>
/// <remarks>
/// Make one for each secret, and compare it with each signature the sender sent. A sender may send several, and anybody may send hundreds: the
/// body is hashed once for each secret, however many there are.
/// </remarks>
public sealed class WebhookSignature {
    private readonly byte[] _expected;

    private WebhookSignature(byte[] expected) {
        _expected = expected;
    }

    /// <summary>The signature of <paramref name="content"/>.</summary>
    /// <param name="key">The secret, as the bytes the sender signs with.</param>
    /// <param name="content">The bytes that are signed.</param>
    public static WebhookSignature Of(ReadOnlySpan<byte> key, ReadOnlySpan<byte> content) {
        return new WebhookSignature(HMACSHA256.HashData(key, content));
    }

    /// <summary>Whether <paramref name="signature"/>, in hexadecimal digits, is this one.</summary>
    /// <param name="signature">The signature the sender sent, without anything before it.</param>
    public bool MatchesHex(ReadOnlySpan<char> signature) {
        Span<byte> sent = stackalloc byte[HMACSHA256.HashSizeInBytes];
        return signature.Length == 2 * HMACSHA256.HashSizeInBytes
               && Convert.FromHexString(signature, sent, out _, out var written) == OperationStatus.Done
               && written == sent.Length
               && CryptographicOperations.FixedTimeEquals(_expected, sent);
    }

    /// <summary>Whether <paramref name="signature"/>, in base64, is this one.</summary>
    /// <param name="signature">The signature the sender sent, without anything before it.</param>
    public bool MatchesBase64(ReadOnlySpan<char> signature) {
        Span<byte> sent = stackalloc byte[HMACSHA256.HashSizeInBytes];
        return Convert.TryFromBase64Chars(signature, sent, out var written) && written == sent.Length
                                                                            && CryptographicOperations.FixedTimeEquals(_expected, sent);
    }
}
