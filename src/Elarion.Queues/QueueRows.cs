using Elarion.Abstractions;
using Elarion.Abstractions.Queues;
using Elarion.Sql;
using Elarion.StoredErrorJson;

namespace Elarion.Queues;

[SqlRecord]
internal sealed partial record MessageRow {
    public required Guid Id { get; init; }
    public required string Name { get; init; }
    public required string Queue { get; init; }
    public required string Body { get; init; }
    public required string State { get; init; }
    public required DateTimeOffset DueOnUtc { get; init; }
    public required int Attempt { get; init; }

    /// <summary>The workers that died with it.</summary>
    public required int Losses { get; init; }

    public Guid? WorkerId { get; init; }

    /// <summary>Which call of its worker has it, where the calls of a batch queue are counted across nodes.</summary>
    public int? CallNo { get; init; }

    public required DateTimeOffset EnqueuedOnUtc { get; init; }
    public string? Error { get; init; }
    public string? Key { get; init; }

    /// <summary>Its place among the messages of its key in order: above zero while it holds it, below once it gave it up.</summary>
    public long? OrderNo { get; init; }

    public required bool OrderContinues { get; init; }
    public required bool OneWaiting { get; init; }
    public required bool CancelRequested { get; init; }
    public DateTimeOffset? StartedOnUtc { get; init; }

    /// <summary>How often a handler asked to wait; null until one does, as the two below.</summary>
    public int? PostponedCount { get; init; }

    public long? PostponedMs { get; init; }

    /// <summary>What the handler said; null again once the message failed.</summary>
    public string? PostponedReason { get; init; }

    /// <summary>Since when no node that tried could read it; null again once one did.</summary>
    public DateTimeOffset? UnreadableSinceUtc { get; init; }

    public string? Role { get; init; }
    public string? TenantId { get; init; }
    public string? TraceParent { get; init; }

    /// <summary>Until when it may begin, or null.</summary>
    public DateTimeOffset? ExpiresOnUtc { get; init; }

    /// <summary>Who outside the application has it: a running message has either this or a worker.</summary>
    public string? TakenBy { get; init; }

    public DateTimeOffset? TakenUntil { get; init; }

    /// <summary>The message as its consumer opens it.</summary>
    public StoredMessage ToStored() {
        return new StoredMessage { Id = Id, Name = Name, Queue = Queue, Body = Body, DueAt = DueOnUtc, Key = Key, Role = Role };
    }

    public MessageInfo ToInfo() {
        return new MessageInfo {
            Id = Id, Name = Name, Queue = Queue, Key = Key, State = MessageStates.Parse(State), EnqueuedAt = EnqueuedOnUtc,
            DueAt = DueOnUtc, Attempts = Attempt, StartedAt = StartedOnUtc, Error = StoredError.Read(Error), Postponement = Postponement, UnreadableSince = UnreadableSinceUtc,
            CancelRequested = CancelRequested, ExpiresAt = ExpiresOnUtc, TakenBy = TakenBy, TakenUntil = TakenUntil
        };
    }

    /// <summary>The message as the consumer that has it gets it.</summary>
    public TakenMessage ToTaken() {
        return new TakenMessage {
            Id = Id, Name = Name, Key = Key, Body = Body, Attempt = Attempt, TraceParent = TraceParent, TakenUntil = TakenUntil!.Value,
            CancelRequested = CancelRequested
        };
    }

    /// <summary>The end of the message, as it was read.</summary>
    public MessageEnd ToEnd(MessageOutcome outcome, AppError? error, object? request = null) {
        return new MessageEnd {
            Id = Id, Name = Name, Queue = Queue, Key = Key, Outcome = outcome, Attempts = Attempt, DueAt = DueOnUtc,
            StartedAt = StartedOnUtc,
            Error = error ?? StoredError.Read(Error), Postponement = Postponement, Request = request
        };
    }

    private MessagePostponement? Postponement => PostponedCount is { } count
        ? new MessagePostponement { Count = count, Total = TimeSpan.FromMilliseconds(PostponedMs ?? 0), Reason = PostponedReason }
        : null;
}

/// <summary>A due message whose key no other claim looks at now.</summary>
[SqlRecord]
internal sealed partial record Candidate {
    public required Guid Id { get; init; }
    public string? Key { get; init; }
}

/// <summary>A queue with something due: messages no worker was lost with, some lost with one, some with more.</summary>
[SqlRecord]
internal sealed partial record DueQueue {
    public required string Queue { get; init; }
    public required bool Fresh { get; init; }
    public required bool Suspect { get; init; }
    public required bool Alone { get; init; }

    /// <summary>When a message of it is due next, or its hold ends, if nothing is due now and the look asked for it.</summary>
    public DateTimeOffset? NextOnUtc { get; init; }

    public bool HasDue => Fresh || Suspect || Alone;
}

/// <summary>What a node that may be the only one learns with the renewal of its lease.</summary>
[SqlRecord]
internal sealed partial record RenewalRow {
    public required bool Renewed { get; init; }

    /// <summary>Whether another worker is registered, one that died included.</summary>
    public required bool Others { get; init; }

    /// <summary>The messages this worker has in the database.</summary>
    public required long Running { get; init; }
}

/// <summary>A message that is over, or, without an id, when the next one will be.</summary>
[SqlRecord]
internal sealed partial record OverRow {
    public Guid? Id { get; init; }
    public DateTimeOffset? NextOnUtc { get; init; }
}

/// <summary>How many messages of a queue are in a state.</summary>
[SqlRecord]
internal sealed partial record StateCount {
    public required string Queue { get; init; }
    public required string State { get; init; }
    public required long Messages { get; init; }
    public DateTimeOffset? OldestDue { get; init; }
}

/// <summary>A queue that is paused or held.</summary>
[SqlRecord]
internal sealed partial record QueueStateRow {
    public required string Queue { get; init; }
    public DateTimeOffset? PausedOnUtc { get; init; }
    public string? PauseNote { get; init; }
    public DateTimeOffset? HeldUntil { get; init; }
    public string? HoldReason { get; init; }
}

/// <summary>How many keys of a queue are held.</summary>
[SqlRecord]
internal sealed partial record HeldKeyCount {
    public required string Queue { get; init; }
    public required long Keys { get; init; }
}

/// <summary>A key that is held.</summary>
[SqlRecord]
internal sealed partial record HeldKeyRow {
    public required string Key { get; init; }
    public required DateTimeOffset HeldUntil { get; init; }
    public string? HoldReason { get; init; }
}

internal static class MessageStates {
    public const string Waiting = "waiting";
    public const string Blocked = "blocked";
    public const string Running = "running";
    public const string Dead = "dead";

    public static MessageState Parse(string state) {
        return state switch {
            Waiting => MessageState.Waiting,
            Blocked => MessageState.Blocked,
            Running => MessageState.Running,
            _ => MessageState.Dead
        };
    }

    public static string Of(MessageState state) {
        return state switch {
            MessageState.Waiting => Waiting,
            MessageState.Blocked => Blocked,
            MessageState.Running => Running,
            _ => Dead
        };
    }
}

/// <summary>A transaction of the database that has been open for long.</summary>
[SqlRecord]
internal sealed partial record OpenTransaction {
    public required int Pid { get; init; }
    public string? ApplicationName { get; init; }
    public string? State { get; init; }
    public required DateTimeOffset StartedOnUtc { get; init; }
}

/// <summary>The messages of one name, queue and state (<see cref="IQueueStore.CountAsync"/>).</summary>
[SqlRecord]
internal sealed partial record NameCount {
    public required string Name { get; init; }
    public required string Queue { get; init; }
    public required string State { get; init; }
    public required long Messages { get; init; }
    public DateTimeOffset? OldestDue { get; init; }
}
