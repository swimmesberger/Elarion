using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Elarion.WebhookSignatures;

/// <summary>
/// The signature of Standard Webhooks, version 1: an HMAC with SHA-256 over the id, the time and the bytes of the body. Compiled into the
/// packages that send webhooks, receive them, and test that.
/// </summary>
internal static class StandardWebhooks {
    /// <summary>What a secret starts with as people see it.</summary>
    public const string SecretPrefix = "whsec_";

    /// <summary>What a signature of version 1 starts with.</summary>
    public const string SignaturePrefix = "v1,";

    public const string IdHeader = "webhook-id";
    public const string TimeHeader = "webhook-timestamp";
    public const string SignatureHeader = "webhook-signature";

    /// <summary>The fewest bytes a secret may have, after the standard. Less is a word somebody typed, and can be guessed.</summary>
    public const int MinKeyBytes = 24;

    /// <summary>The bytes a secret signs with, or <see langword="null"/> when it is none. The prefix may be missing, as in some settings pages.</summary>
    public static byte[]? KeyOf(string secret) {
        var text = secret.StartsWith(SecretPrefix, StringComparison.Ordinal) ? secret.AsSpan(SecretPrefix.Length) : secret;
        var key = new byte[text.Length];
        return Convert.TryFromBase64Chars(text, key, out var length) && length >= MinKeyBytes ? key[..length] : null;
    }

    /// <summary>What is signed.</summary>
    public static byte[] ContentOf(string id, string time, ReadOnlySpan<byte> body) {
        return [.. Encoding.UTF8.GetBytes($"{id}.{time}."), .. body];
    }

    /// <summary>A time as the header has it.</summary>
    public static string TimeOf(DateTimeOffset at) {
        return at.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
    }

    /// <summary>The three headers of a call.</summary>
    /// <param name="id">The id, the same in every attempt.</param>
    /// <param name="at">The time of the attempt.</param>
    /// <param name="body">The bytes that are sent.</param>
    /// <param name="keys">What signs, the newest first.</param>
    public static KeyValuePair<string, string>[] Sign(string id, DateTimeOffset at, ReadOnlySpan<byte> body, IEnumerable<byte[]> keys) {
        var time = TimeOf(at);
        var content = ContentOf(id, time, body);
        return [
            new KeyValuePair<string, string>(IdHeader, id),
            new KeyValuePair<string, string>(TimeHeader, time),
            new KeyValuePair<string, string>(SignatureHeader,
                string.Join(' ', keys.Select(key => SignaturePrefix + Convert.ToBase64String(HMACSHA256.HashData(key, content)))))
        ];
    }
}
