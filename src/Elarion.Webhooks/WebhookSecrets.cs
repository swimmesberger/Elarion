using System.Security.Cryptography;
using Elarion.Abstractions.Protection;
using Elarion.WebhookSignatures;

namespace Elarion.Webhooks;

/// <summary>The secret of an endpoint and the signature it makes, after version 1 of Standard Webhooks.</summary>
internal static class WebhookSecrets {
    private const int Length = 32;

    /// <summary>How long the secret before a change signs as well.</summary>
    public static readonly TimeSpan PreviousLasts = TimeSpan.FromHours(24);

    /// <summary>What binds the protected secret of an endpoint to it.</summary>
    public static string PurposeOf(Guid endpointId) {
        return $"elarion.webhooks.secret/{endpointId:D}";
    }

    public static string Create() {
        return StandardWebhooks.SecretPrefix + Convert.ToBase64String(RandomNumberGenerator.GetBytes(Length));
    }

    /// <summary>The headers of one attempt. The id is that of the event, the same in every attempt; the time is that of the attempt.</summary>
    /// <param name="eventId">The event.</param>
    /// <param name="at">The time of the attempt.</param>
    /// <param name="body">The bytes that are sent.</param>
    /// <param name="secrets">The secrets that sign, the newest first.</param>
    public static KeyValuePair<string, string>[] Headers(Guid eventId, DateTimeOffset at, ReadOnlySpan<byte> body, IEnumerable<string> secrets) {
        return StandardWebhooks.Sign(eventId.ToString("D"), at, body, secrets.Select(KeyOf));
    }

    /// <summary>The secrets that sign now, the newest first.</summary>
    public static IReadOnlyList<string> Open(IColumnProtector protector, Guid endpointId, ProtectedValue secret, ProtectedValue? previous,
        DateTimeOffset? previousUntil, DateTimeOffset now) {
        var purpose = PurposeOf(endpointId);
        var current = protector.Unprotect(purpose, secret).Plaintext;
        return previous is not null && previousUntil > now ? [current, protector.Unprotect(purpose, previous).Plaintext] : [current];
    }

    private static byte[] KeyOf(string secret) {
        return StandardWebhooks.KeyOf(secret) ?? throw new FormatException("The stored secret of a webhook endpoint cannot be read.");
    }
}
