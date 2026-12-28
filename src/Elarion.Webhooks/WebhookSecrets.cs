using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Elarion.Abstractions.Protection;

namespace Elarion.Webhooks;

/// <summary>The secret of an endpoint and the signature it makes, after version 1 of Standard Webhooks.</summary>
internal static class WebhookSecrets {
    private const string Prefix = "whsec_";
    private const int Length = 32;

    /// <summary>How long the secret before a change signs as well.</summary>
    public static readonly TimeSpan PreviousLasts = TimeSpan.FromHours(24);

    /// <summary>What binds the protected secret of an endpoint to it.</summary>
    public static string PurposeOf(Guid endpointId) {
        return $"elarion.webhooks.secret/{endpointId:D}";
    }

    public static string Create() {
        return Prefix + Convert.ToBase64String(RandomNumberGenerator.GetBytes(Length));
    }

    /// <summary>The headers of one attempt. The id is that of the event, the same in every attempt; the time is that of the attempt.</summary>
    /// <param name="eventId">The event.</param>
    /// <param name="at">The time of the attempt.</param>
    /// <param name="body">The bytes that are sent.</param>
    /// <param name="secrets">The secrets that sign, the newest first.</param>
    public static KeyValuePair<string, string>[] Headers(Guid eventId, DateTimeOffset at, ReadOnlySpan<byte> body, IEnumerable<string> secrets) {
        var id = eventId.ToString("D");
        var time = at.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
        byte[] signed = [.. Encoding.UTF8.GetBytes($"{id}.{time}."), .. body];
        return [
            new KeyValuePair<string, string>("webhook-id", id),
            new KeyValuePair<string, string>("webhook-timestamp", time),
            new KeyValuePair<string, string>("webhook-signature",
                string.Join(' ', secrets.Select(secret => "v1," + Convert.ToBase64String(HMACSHA256.HashData(KeyOf(secret), signed)))))
        ];
    }

    /// <summary>The secrets that sign now, the newest first.</summary>
    public static IReadOnlyList<string> Open(IColumnProtector protector, Guid endpointId, ProtectedValue secret, ProtectedValue? previous,
        DateTimeOffset? previousUntil, DateTimeOffset now) {
        var purpose = PurposeOf(endpointId);
        var current = protector.Unprotect(purpose, secret).Plaintext;
        return previous is not null && previousUntil > now ? [current, protector.Unprotect(purpose, previous).Plaintext] : [current];
    }

    private static byte[] KeyOf(string secret) {
        return Convert.FromBase64String(secret[Prefix.Length..]);
    }
}
