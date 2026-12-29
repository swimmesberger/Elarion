using Elarion.Sql;

namespace Elarion.WebPush.Sql;

/// <summary>
/// One browser push subscription in <c>elarion_push_subscriptions</c>, unique by <see cref="Endpoint"/>. The
/// <see cref="Id"/> is stable across re-subscribes of the same endpoint.
/// </summary>
[SqlRecord("elarion_push_subscriptions")]
internal sealed partial record PushSubscriptionRow {
    [SqlKey]
    public required Guid Id { get; init; }

    public required string Endpoint { get; init; }

    public required string P256dh { get; init; }

    public required string Auth { get; init; }

    public required string UserId { get; init; }

    public string? UserAgent { get; init; }

    public DateTimeOffset CreatedOnUtc { get; init; }

    public DateTimeOffset LastSeenOnUtc { get; init; }

    public PushSubscription ToSubscription() {
        return new PushSubscription {
            Endpoint = Endpoint,
            P256dh = P256dh,
            Auth = Auth,
            UserId = UserId,
            UserAgent = UserAgent,
            CreatedAt = CreatedOnUtc,
            LastSeenAt = LastSeenOnUtc
        };
    }
}

/// <summary>A device and its owner, without the keys: what an enqueued notification is for.</summary>
[SqlRecord("elarion_push_subscriptions")]
internal sealed partial record PushSubscriptionOwnerRow {
    [SqlKey]
    public required Guid Id { get; init; }

    public required string UserId { get; init; }
}

/// <summary>The application server's VAPID key pair in <c>elarion_vapid_keys</c>, the private half protected at rest.</summary>
[SqlRecord("elarion_vapid_keys")]
internal sealed partial record VapidKeyRow {
    /// <summary>The name of the one pair the store keeps.</summary>
    public const string DefaultName = "default";

    [SqlKey]
    public required string Name { get; init; }

    public required string PublicKey { get; init; }

    /// <summary>The protected private key; plaintext only in a row from before protection existed.</summary>
    public required string PrivateKey { get; init; }

    /// <summary>The protection scheme, or <see langword="null"/> for a row from before protection existed.</summary>
    public string? Protection { get; init; }

    public DateTimeOffset CreatedOnUtc { get; init; }
}
