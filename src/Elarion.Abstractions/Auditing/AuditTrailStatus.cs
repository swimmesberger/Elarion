namespace Elarion.Abstractions.Auditing;

/// <summary>Whether the audit trail is sealed, how long it is kept, and how far it reaches.</summary>
public sealed record AuditTrailStatus {
    /// <summary>Whether the host seals its audit trail, so that a later change shows.</summary>
    public required bool Sealed { get; init; }

    /// <summary>How long an entry is kept; <see langword="null"/> for ever.</summary>
    public TimeSpan? RetainFor { get; init; }

    /// <summary>
    /// What the trail holds; <see langword="null"/> for a caller in a tenant who sees a part of it, because the numbers are
    /// those of every tenant.
    /// </summary>
    public AuditTrailExtent? Extent { get; init; }
}

/// <summary>What an audit trail holds, for a caller who sees the whole of it.</summary>
public sealed record AuditTrailExtent {
    /// <summary>When the oldest entry was made; <see langword="null"/> while the trail is empty.</summary>
    public DateTimeOffset? OldestAt { get; init; }

    /// <summary>The number of the newest seal; <see langword="null"/> without one.</summary>
    public long? NewestSeal { get; init; }

    /// <summary>When the newest seal was made. One that lies back further than the interval of the sealing says that it stopped.</summary>
    public DateTimeOffset? NewestSealAt { get; init; }

    /// <summary>The entries that wait for a seal; zero in a trail that is not sealed.</summary>
    public long Waiting { get; init; }

    /// <summary>When the oldest entry that waits for a seal was made.</summary>
    public DateTimeOffset? OldestWaitingAt { get; init; }
}
