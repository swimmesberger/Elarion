using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace Elarion.DataProtection.PostgreSql;

/// <summary>
/// The encrypted form of an entry (ADR-0261, decision 3), version 1: the version byte, a random nonce of 12 bytes, the
/// ciphertext of AES-256-GCM and its tag of 16 bytes. The version, the entry's name, the id of the master key and the
/// application name are authenticated with it, so an entry copied to another place does not open.
/// </summary>
/// <remarks>
/// A stored form: a later one gets the next version and is read beside this one, and this one never changes. Random nonces
/// are safe because a master key encrypts a handful of entries a year.
/// </remarks>
internal static class KeyRingCipher {
    public const byte Version = 1;
    public const int TagLength = 16;

    private const int NonceLength = 12;

    public static byte[] Encrypt(MasterKey key, string name, string applicationName, ReadOnlySpan<byte> plaintext) {
        Span<byte> nonce = stackalloc byte[NonceLength];
        RandomNumberGenerator.Fill(nonce);
        return Encrypt(key, name, applicationName, plaintext, nonce);
    }

    /// <summary>With the nonce given, for the known-answer tests.</summary>
    internal static byte[] Encrypt(MasterKey key, string name, string applicationName, ReadOnlySpan<byte> plaintext,
        ReadOnlySpan<byte> nonce) {
        var payload = new byte[1 + NonceLength + plaintext.Length + TagLength];
        payload[0] = Version;
        nonce.CopyTo(payload.AsSpan(1));
        using var cipher = key.CreateCipher();
        cipher.Encrypt(nonce, plaintext, payload.AsSpan(1 + NonceLength, plaintext.Length), payload.AsSpan(^TagLength..),
            AuthenticatedData(key.Id, name, applicationName));
        return payload;
    }

    /// <summary>Whether this build knows the version the payload was written in; an empty one has none.</summary>
    public static bool KnowsVersion(ReadOnlySpan<byte> payload) {
        return payload.IsEmpty || payload[0] == Version;
    }

    /// <summary>
    /// The plaintext, or <see langword="null"/> when the payload was not encrypted under <paramref name="key"/> for this name and
    /// application, or was changed.
    /// </summary>
    public static byte[]? Decrypt(MasterKey key, string name, string applicationName, ReadOnlySpan<byte> payload) {
        if (payload.Length < 1 + NonceLength + TagLength || payload[0] != Version) return null;

        var plaintext = new byte[payload.Length - 1 - NonceLength - TagLength];
        using var cipher = key.CreateCipher();
        try {
            cipher.Decrypt(payload.Slice(1, NonceLength), payload.Slice(1 + NonceLength, plaintext.Length), payload[^TagLength..],
                plaintext, AuthenticatedData(key.Id, name, applicationName));
            return plaintext;
        }
        catch (AuthenticationTagMismatchException) {
            return null;
        }
    }

    // Each text with its length in front, so no two sets of texts give the same bytes.
    private static byte[] AuthenticatedData(string masterKeyId, string name, string applicationName) {
        var data = new byte[1 + Size(name) + Size(masterKeyId) + Size(applicationName)];
        data[0] = Version;
        var rest = data.AsSpan(1);
        Write(ref rest, name);
        Write(ref rest, masterKeyId);
        Write(ref rest, applicationName);
        return data;

        static int Size(string text) {
            return sizeof(int) + Encoding.UTF8.GetByteCount(text);
        }

        static void Write(ref Span<byte> target, string text) {
            var length = Encoding.UTF8.GetBytes(text, target[sizeof(int)..]);
            BinaryPrimitives.WriteInt32BigEndian(target, length);
            target = target[(sizeof(int) + length)..];
        }
    }
}
