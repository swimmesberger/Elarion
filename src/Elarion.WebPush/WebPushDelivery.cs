namespace Elarion.WebPush;

/// <summary>What became of a notification for one device (<see cref="IWebPushSender.SendToSubscriptionAsync"/>).</summary>
public sealed record WebPushDelivery {
    /// <summary>What the push service did.</summary>
    public required WebPushDeliveryOutcome Outcome { get; init; }

    /// <summary>The HTTP status the push service answered, or <see langword="null"/> when it answered none.</summary>
    public int? StatusCode { get; init; }

    /// <summary>Why it was not delivered, in the push service's words where it gave any.</summary>
    public string? Reason { get; init; }

    /// <summary>
    /// How long the push service asked to wait before the next attempt, after <see cref="WebPushDeliveryOutcome.Failed"/>;
    /// <see langword="null"/> when it named no time.
    /// </summary>
    public TimeSpan? RetryAfter { get; init; }
}

/// <summary>What a push service did with a notification for one device.</summary>
public enum WebPushDeliveryOutcome {
    /// <summary>It accepted the message, which does not say that the device showed it.</summary>
    Delivered,

    /// <summary>The subscription can never be delivered to (gone, malformed or not allowed) and was deleted.</summary>
    Removed,

    /// <summary>It refused the message for a reason another attempt does not heal, such as a wrong key pair.</summary>
    Refused,

    /// <summary>It was not reached, was busy or had an error of its own; another attempt may succeed.</summary>
    Failed
}
