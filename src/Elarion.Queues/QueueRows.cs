using Elarion.Abstractions.Queues;
using Elarion.Sql;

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
    public string? Role { get; init; }
    public string? TenantId { get; init; }
    public string? TraceParent { get; init; }

    /// <summary>The message as its consumer opens it.</summary>
    public StoredMessage ToStored() {
        return new StoredMessage { Id = Id, Name = Name, Queue = Queue, Body = Body, DueAt = DueOnUtc, Key = Key, Role = Role };
    }

    public MessageInfo ToInfo() {
        return new MessageInfo(Id, State switch {
            MessageStates.Waiting => MessageState.Waiting,
            MessageStates.Blocked => MessageState.Blocked,
            MessageStates.Running => MessageState.Running,
            _ => MessageState.Dead
        }, DueOnUtc, Attempt, Error, CancelRequested);
    }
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

internal static class MessageStates {
    public const string Waiting = "waiting";
    public const string Blocked = "blocked";
    public const string Running = "running";
    public const string Dead = "dead";
}

/// <summary>A transaction of the database that has been open for long.</summary>
[SqlRecord]
internal sealed partial record OpenTransaction {
    public required int Pid { get; init; }
    public string? ApplicationName { get; init; }
    public string? State { get; init; }
    public required DateTimeOffset StartedOnUtc { get; init; }
}
