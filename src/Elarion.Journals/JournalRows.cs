using Elarion.Abstractions.Journals;
using Elarion.Sql;

namespace Elarion.Journals;

/// <summary>A numbered entry.</summary>
[SqlRecord]
internal sealed partial record EntryRow {
    public required long Number { get; init; }
    public required Guid Id { get; init; }
    public required string Name { get; init; }
    public required short Bucket { get; init; }
    public string? Key { get; init; }
    public required string Body { get; init; }
    public string? TenantId { get; init; }
    public string? TraceParent { get; init; }
    public required DateTimeOffset AppendedOnUtc { get; init; }

    public StoredEntry ToStored(string consumer) {
        return new StoredEntry {
            Id = Id, MessageId = JournalHash.MessageId(consumer, Id), Number = Number, Name = Name, Body = Body, Key = Key,
            AppendedAt = AppendedOnUtc, TraceParent = TraceParent
        };
    }
}

[SqlRecord]
internal sealed partial record JournalRow {
    public required string Name { get; init; }
    public required int KeepDays { get; init; }
    public required long LastNumber { get; init; }
    public int? Part { get; init; }
    public DateTimeOffset? PartBeganOnUtc { get; init; }
}

/// <summary>A run of numbers whose entries are kept and dropped together.</summary>
[SqlRecord]
internal sealed partial record PartRow {
    public required int Part { get; init; }
    public required string Journal { get; init; }
    public required long FirstNumber { get; init; }

    /// <summary>Its last number, once it takes no more entries.</summary>
    public long? LastNumber { get; init; }

    public DateTimeOffset? EndedOnUtc { get; init; }
}

[SqlRecord]
internal sealed partial record ConsumerRow {
    public required string Name { get; init; }
    public required string Journal { get; init; }
    public required DateTimeOffset CreatedOnUtc { get; init; }
    public DateTimeOffset? PausedOnUtc { get; init; }
    public string? PauseNote { get; init; }
    public long? LostFrom { get; init; }
    public long? LostTo { get; init; }

    /// <summary>The consumer that took its position over: the same one under a new name.</summary>
    public string? RenamedTo { get; init; }

    /// <summary>Counts what others change of its slices, so their worker reads them again.</summary>
    public required int Revision { get; init; }
}

[SqlRecord]
internal sealed partial record SliceRow {
    public required string Consumer { get; init; }
    public required short Slice { get; init; }
    public required long Position { get; init; }

    /// <summary>Goes up when the position is set or the worker is another one; every move names it.</summary>
    public required int Version { get; init; }

    public Guid? WorkerId { get; init; }

    /// <summary>Whether the private queue may hold an entry of the slice.</summary>
    public required bool HasFailed { get; init; }

    /// <summary>How many entries run alone, because a worker died with one of them.</summary>
    public required int Careful { get; init; }

    /// <summary>The number of the entry that runs alone, or did when its worker was lost.</summary>
    public long? Trying { get; init; }

    /// <summary>
    /// Whether the worker of the slice began to run <see cref="Trying"/>. Without it the entry waits for its turn, and is not
    /// the reason when the worker dies.
    /// </summary>
    public required bool Running { get; init; }

    /// <summary>How many workers died while it ran alone.</summary>
    public required int Losses { get; init; }

    public DateTimeOffset? HeldUntil { get; init; }
    public string? HoldReason { get; init; }
}

/// <summary>What one look says about a consumer and its journal.</summary>
[SqlRecord]
internal sealed partial record LookRow {
    public required string Consumer { get; init; }
    public required int Revision { get; init; }
    public required bool Stopped { get; init; }
    public string? RenamedTo { get; init; }
    public required string Journal { get; init; }
    public required long LastNumber { get; init; }

    /// <summary>The part that takes its entries.</summary>
    public int? Part { get; init; }

    /// <summary>Whether something waits for its number.</summary>
    public required bool Waits { get; init; }
}

/// <summary>Where a journal ends.</summary>
[SqlRecord]
internal sealed partial record EndRow {
    public required long LastNumber { get; init; }
    public int? Part { get; init; }

    /// <summary>Whether something waits for its number.</summary>
    public required bool Waits { get; init; }

    /// <summary>Whether a worker of another process is registered in the store, or was when it died.</summary>
    public required bool Others { get; init; }
}

/// <summary>What a node that may be the only one learns with the renewal of its lease.</summary>
[SqlRecord]
internal sealed partial record RenewalRow {
    public required bool Renewed { get; init; }

    /// <summary>Whether another worker is registered, one that died included.</summary>
    public required bool Others { get; init; }
}

/// <summary>What a journal keeps.</summary>
[SqlRecord]
internal sealed partial record BoundsRow {
    public required long LastNumber { get; init; }

    /// <summary>The first number that is kept, or <see langword="null"/> when none is.</summary>
    public long? FirstNumber { get; init; }
}

[SqlRecord]
internal sealed partial record WorkerRow {
    public required Guid Id { get; init; }

    /// <summary>The names of the consumers it knows, one a line.</summary>
    public required string Consumers { get; init; }

    /// <summary>Whether its lease is over, so its slices are free.</summary>
    public required bool Gone { get; init; }

    /// <summary>Whether it missed renewals: it may be dead, so it gets no slice, and those it has are free once it is gone.</summary>
    public required bool Silent { get; init; }

    public required DateTimeOffset StartedOn { get; init; }

    /// <summary>When it gets slices beside a worker that is older than that.</summary>
    public required DateTimeOffset CountsFrom { get; init; }

    /// <summary>Whether that time is over.</summary>
    public required bool Counts { get; init; }
}

/// <summary>A consumer as an operator sees it.</summary>
[SqlRecord]
internal sealed partial record ConsumerState {
    public required string Name { get; init; }
    public required string Journal { get; init; }
    public DateTimeOffset? PausedOnUtc { get; init; }
    public string? PauseNote { get; init; }
    public long? LostFrom { get; init; }
    public long? LostTo { get; init; }
    public required long LastNumber { get; init; }
    public required long Position { get; init; }
    public DateTimeOffset? HeldUntil { get; init; }
    public string? HoldReason { get; init; }
}
