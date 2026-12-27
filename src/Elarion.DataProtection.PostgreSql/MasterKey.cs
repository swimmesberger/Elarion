using System.Buffers.Text;
using System.Security.Cryptography;

namespace Elarion.DataProtection.PostgreSql;

/// <summary>
/// A master key (ADR-0261, decision 4): 32 random bytes, written as <c>elmk1_</c> and 48 URL-safe characters that hold the
/// bytes and the first four bytes of their SHA-256. It keeps only what it derives: the key entries are encrypted with, and
/// the id that names it beside each entry and in messages.
/// </summary>
/// <remarks>
/// The labels of the derivation and the form of the text are stored data: changing one makes every key ring unreadable. The
/// known-answer tests hold them.
/// </remarks>
internal sealed class MasterKey {
    public const string Prefix = "elmk1_";

    private const int SecretLength = 32;
    private const int ChecksumLength = 4;
    private const int EncodedLength = 48;
    private const string MakeOne = "Make one with the application's command 'key-ring new-master-key'";

    private readonly byte[] _encryptionKey;

    private MasterKey(ReadOnlySpan<byte> secret) {
        _encryptionKey = new byte[SecretLength];
        HKDF.DeriveKey(HashAlgorithmName.SHA256, secret, _encryptionKey, default, "Elarion.DataProtection key ring v1 encryption"u8);
        Span<byte> id = stackalloc byte[8];
        HKDF.DeriveKey(HashAlgorithmName.SHA256, secret, id, default, "Elarion.DataProtection key ring v1 id"u8);
        Id = Convert.ToHexStringLower(id);
    }

    /// <summary>Names the master key; the key cannot be found from it.</summary>
    public string Id { get; }

    /// <summary>The text of a new master key.</summary>
    public static string Generate() {
        Span<byte> bytes = stackalloc byte[SecretLength + ChecksumLength];
        Span<byte> hash = stackalloc byte[SHA256.HashSizeInBytes];
        try {
            RandomNumberGenerator.Fill(bytes[..SecretLength]);
            SHA256.HashData(bytes[..SecretLength], hash);
            hash[..ChecksumLength].CopyTo(bytes[SecretLength..]);
            return Prefix + Base64Url.EncodeToString(bytes);
        }
        finally {
            CryptographicOperations.ZeroMemory(bytes);
            CryptographicOperations.ZeroMemory(hash);
        }
    }

    /// <summary>
    /// Reads a master key. A text that never was one and a master key that lost or changed a character are refused with
    /// different messages, and neither message repeats the text.
    /// </summary>
    /// <param name="text">The configured text.</param>
    /// <param name="setting">The configuration key it came from, for the message.</param>
    /// <exception cref="KeyRingException">The text is no master key, or a damaged one.</exception>
    public static MasterKey Parse(string text, string setting) {
        ArgumentNullException.ThrowIfNull(text);
        // A value read from a file often ends with a line break.
        var trimmed = text.AsSpan().Trim();
        if (!trimmed.StartsWith(Prefix, StringComparison.Ordinal))
            throw new KeyRingException(KeyRingFailure.Configuration,
                $"{setting} is not a master key: a master key starts with '{Prefix}', and no password or other generated "
                + $"value is accepted in its place. {MakeOne}.");

        var encoded = trimmed[Prefix.Length..];
        Span<byte> bytes = stackalloc byte[SecretLength + ChecksumLength];
        Span<byte> hash = stackalloc byte[SHA256.HashSizeInBytes];
        try {
            if (encoded.Length != EncodedLength
                || !Base64Url.TryDecodeFromChars(encoded, bytes, out var written) || written != bytes.Length)
                throw Damaged(setting);

            SHA256.HashData(bytes[..SecretLength], hash);
            if (!CryptographicOperations.FixedTimeEquals(hash[..ChecksumLength], bytes[SecretLength..])) throw Damaged(setting);

            return new MasterKey(bytes[..SecretLength]);
        }
        catch (FormatException) {
            throw Damaged(setting);
        }
        finally {
            CryptographicOperations.ZeroMemory(bytes);
            CryptographicOperations.ZeroMemory(hash);
        }
    }

    /// <summary>The cipher of the key ring's entries under this master key; the caller disposes it.</summary>
    public AesGcm CreateCipher() {
        return new AesGcm(_encryptionKey, KeyRingCipher.TagLength);
    }

    /// <summary>The id, so the key itself is never written by accident.</summary>
    public override string ToString() {
        return Id;
    }

    private static KeyRingException Damaged(string setting) {
        return new KeyRingException(KeyRingFailure.Configuration,
            $"{setting} is a damaged master key: a master key has {Prefix.Length + EncodedLength} characters and a checksum, and "
            + "this one lost or changed a character. Copy it again from where it is kept; do not make a new one, which would "
            + "not open the key ring.");
    }
}
