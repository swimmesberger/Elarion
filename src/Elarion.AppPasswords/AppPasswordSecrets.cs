using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;

namespace Elarion.AppPasswords;

/// <summary>
/// How app-password secrets are made and hashed (ADR-0111). The hash is a compatibility contract: an application that
/// moves its own app passwords into Elarion's store keeps its rows when its old store used the same encoding.
/// </summary>
public static class AppPasswordSecrets {
    /// <summary>The random bytes of a new secret: 32, so 256 bits.</summary>
    public const int RandomByteCount = 32;

    /// <summary>The longest secret a verification looks up; a longer one is refused without hashing it.</summary>
    public const int MaxSecretLength = 512;

    /// <summary>The characters of the checksum a new secret ends in: 6.</summary>
    public const int ChecksumLength = 6;

    private const string Base62Digits = "0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz";

    // 32 bytes as base64url without padding.
    private const int RandomLength = 43;

    /// <summary>
    /// Creates a secret: <paramref name="prefix"/>, then <see cref="RandomByteCount"/> bytes from
    /// <see cref="RandomNumberGenerator"/>, base64url-encoded without padding (43 characters), then the checksum of both
    /// (<see cref="ChecksumLength"/> characters) that <see cref="HasValidChecksum"/> checks.
    /// </summary>
    /// <param name="prefix">The prefix, as <see cref="AppPasswordOptions.SecretPrefix"/>.</param>
    public static string Generate(string prefix) {
        ArgumentNullException.ThrowIfNull(prefix);
        Span<byte> random = stackalloc byte[RandomByteCount];
        RandomNumberGenerator.Fill(random);
        var body = prefix + Base64Url.EncodeToString(random);
        CryptographicOperations.ZeroMemory(random);
        Span<char> checksum = stackalloc char[ChecksumLength];
        WriteChecksum(body, checksum);
        return string.Concat(body, checksum);
    }

    /// <summary>
    /// Whether <paramref name="secret"/> has the form of a new secret, under any prefix, and ends in the right checksum
    /// (ADR-0267): what a scanner for leaked secrets, a log filter or a commit hook asks, without a request.
    /// </summary>
    /// <remarks>
    /// The checksum is the CRC-32 of zlib over the ASCII bytes of everything before it, in base 62 with the digits
    /// <c>0-9A-Za-z</c>, padded with <c>0</c>. <see langword="false"/> does not mean that a secret is refused: one issued
    /// before secrets had a checksum, or moved over from another store, has none and still verifies. So never refuse a
    /// credential by this; <see cref="IAppPasswords"/> does not either. <see langword="true"/> does not mean that the secret
    /// exists, because anyone can compute a checksum.
    /// </remarks>
    /// <param name="secret">The text to check, without anything around it.</param>
    /// <example>
    /// <code>
    /// foreach (Match match in Regex.Matches(text, @"\belap_[A-Za-z0-9_-]{43}[0-4][0-9A-Za-z]{5}\b"))
    ///     if (AppPasswordSecrets.HasValidChecksum(match.Value)) Report(match.Index);
    /// </code>
    /// </example>
    public static bool HasValidChecksum(ReadOnlySpan<char> secret) {
        if (secret.Length < RandomLength + ChecksumLength || !IsUrlSafe(secret)) return false;
        Span<char> expected = stackalloc char[ChecksumLength];
        WriteChecksum(secret[..^ChecksumLength], expected);
        return secret[^ChecksumLength..].SequenceEqual(expected);
    }

    /// <summary>
    /// The stored hash of <paramref name="secret"/>: SHA-256 over the UTF-8 bytes of the whole secret as the client
    /// sends it, prefix included, as standard Base64 with padding (44 characters).
    /// </summary>
    /// <example>
    /// <code>
    /// // The same value in SQL, for a migration that copies rows from an old store keeping SHA-256 hex:
    /// // encode(decode(old_hash_hex, 'hex'), 'base64')
    /// string hash = AppPasswordSecrets.ComputeHash("elap_…");
    /// </code>
    /// </example>
    public static string ComputeHash(string secret) {
        ArgumentNullException.ThrowIfNull(secret);
        var byteCount = Encoding.UTF8.GetByteCount(secret);
        var bytes = byteCount <= 1024 ? stackalloc byte[byteCount] : new byte[byteCount];
        Encoding.UTF8.GetBytes(secret, bytes);
        Span<byte> hash = stackalloc byte[SHA256.HashSizeInBytes];
        SHA256.HashData(bytes, hash);
        return Convert.ToBase64String(hash);
    }

    // Six digits of base 62 hold any 32-bit number. The text is ASCII, so a character is its byte.
    private static void WriteChecksum(ReadOnlySpan<char> body, Span<char> destination) {
        // CRC-32/ISO-HDLC bit by bit, as zlib, gzip and PNG define it (reflected polynomial 0xEDB88320). A secret is some
        // fifty characters long, so a table or the System.IO.Hashing package would gain nothing.
        var crc = uint.MaxValue;
        foreach (var c in body) {
            crc ^= c;
            for (var bit = 0; bit < 8; bit++) crc = (crc >> 1) ^ (0xEDB88320u & (0u - (crc & 1u)));
        }

        var value = ~crc;
        for (var i = destination.Length - 1; i >= 0; i--) {
            (value, var digit) = Math.DivRem(value, (uint)Base62Digits.Length);
            destination[i] = Base62Digits[(int)digit];
        }
    }

    /// <summary>Whether <paramref name="value"/> holds only ASCII letters, digits, <c>-</c> and <c>_</c>.</summary>
    internal static bool IsUrlSafe(ReadOnlySpan<char> value) {
        foreach (var c in value)
            if (!char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_'))
                return false;
        return true;
    }
}
