using System.Buffers;
using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;

namespace Elarion.Devices;

/// <summary>
/// The secret half of a device's bearer credential <c>{deviceId}.{token}</c> (ADR-0269). It has 256 random bits, so its
/// SHA-256 can be stored and compared without a slow hash.
/// </summary>
public static class DeviceToken {
    /// <summary>The fewest characters a token has: 32 bytes as base64url.</summary>
    public const int MinLength = 43;

    /// <summary>The most characters a token has.</summary>
    public const int MaxLength = 128;

    private const int SizeBytes = 32;

    private static readonly SearchValues<char> Allowed =
        SearchValues.Create("ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789-_");

    /// <summary>Makes a token of 256 random bits, as a device does before it pairs. For simulators and tests.</summary>
    public static string Create() {
        return Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(SizeBytes));
    }

    /// <summary>
    /// The SHA-256 of the token's text as lowercase hexadecimal, the form Elarion stores and
    /// <see cref="DeviceImport.TokenHash"/> takes.
    /// </summary>
    public static string Hash(string token) {
        ArgumentNullException.ThrowIfNull(token);
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(token)));
    }

    /// <summary>
    /// Whether <paramref name="token"/> has <see cref="MinLength"/> to <see cref="MaxLength"/> characters of base64url.
    /// Whether they are random cannot be told.
    /// </summary>
    public static bool IsWellFormed(ReadOnlySpan<char> token) {
        return token.Length is >= MinLength and <= MaxLength && HasAlphabet(token);
    }

    /// <summary>
    /// Whether <paramref name="text"/> is base64url of any length but none: a credential with such a token is one of a device, if
    /// maybe a wrong one, and belongs to no other scheme.
    /// </summary>
    public static bool HasAlphabet(ReadOnlySpan<char> text) {
        return !text.IsEmpty && !text.ContainsAnyExcept(Allowed);
    }
}
