using System.Diagnostics.CodeAnalysis;
using Microsoft.AspNetCore.Http;

namespace Elarion.Devices.AspNetCore;

/// <summary>The credential <c>Authorization: Bearer {deviceId}.{token}</c>.</summary>
internal static class DeviceBearer {
    private const string Prefix = "Bearer ";

    /// <summary>
    /// Reads the credential, when the request has one of this form: exactly one dot, a device id before it and base64url
    /// after it. A JWT has two dots and an API token none, so those belong to other schemes. A token of a wrong length has
    /// the form and is refused as a wrong one.
    /// </summary>
    public static bool TryRead(HttpRequest request, [NotNullWhen(true)] out string? deviceId,
        [NotNullWhen(true)] out string? token) {
        deviceId = null;
        token = null;
        if (request.Headers.Authorization is not [{ } header]
            || !header.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase))
            return false;

        var credential = header.AsSpan(Prefix.Length).Trim();
        var dot = credential.IndexOf('.');
        if (dot < 0 || !DeviceIds.IsWellFormed(credential[..dot]) || !DeviceToken.HasAlphabet(credential[(dot + 1)..]))
            return false;

        deviceId = credential[..dot].ToString();
        token = credential[(dot + 1)..].ToString();
        return true;
    }
}
