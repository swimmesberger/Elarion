using System.Buffers;
using System.Text;

namespace Elarion.AppPasswords.AspNetCore;

/// <summary>Reads the credentials of HTTP Basic (RFC 7617), for both schemes.</summary>
internal static class BasicCredentials {
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    /// <summary>Decodes <paramref name="encoded"/>, what follows <c>Basic</c> in the header; false when it is malformed.</summary>
    public static bool TryDecode(ReadOnlySpan<char> encoded, out string userName, out string secret) {
        userName = "";
        secret = "";
        if (encoded.IsEmpty) return false;
        var buffer = ArrayPool<byte>.Shared.Rent(encoded.Length);
        try {
            if (!Convert.TryFromBase64Chars(encoded, buffer, out var written)) return false;
            string decoded;
            try {
                decoded = StrictUtf8.GetString(buffer, 0, written);
            }
            catch (DecoderFallbackException) {
                return false;
            }

            // RFC 7617: the user-id cannot contain a colon, the password can, so split at the first one.
            var colon = decoded.IndexOf(':');
            if (colon < 0) return false;
            userName = decoded[..colon];
            secret = decoded[(colon + 1)..];
            return true;
        }
        finally {
            // The buffer held the secret; clear it before it returns to the shared pool.
            ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
        }
    }
}
