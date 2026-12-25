using Elarion.Sql;

namespace Elarion.Queues;

[SqlRecord("elarion_queue_messages")]
internal sealed partial record MessageRow {
    [SqlKey] public required Guid Id { get; init; }
    public required string Name { get; init; }
    public required string Body { get; init; }
    public required string State { get; init; }
    public required DateTimeOffset DueOnUtc { get; init; }
    public required int Attempt { get; init; }
    public required int Losses { get; init; }
    public Guid? WorkerId { get; init; }
    public required DateTimeOffset EnqueuedOnUtc { get; init; }
    public string? Error { get; init; }
    public string? Key { get; init; }

    /// <summary>Its place among the messages of its key in order: above zero while it holds it, below once it gave it up.</summary>
    public long? OrderNo { get; init; }

    public required bool OrderContinues { get; init; }
    public required bool OneWaiting { get; init; }
}

/// <summary>A due message whose key no other claim looks at now.</summary>
[SqlRecord]
internal sealed partial record Candidate {
    public required Guid Id { get; init; }
    public string? Key { get; init; }
}

/// <summary>What an insert that keeps one waiting message wrote.</summary>
[SqlRecord]
internal sealed partial record WrittenMessage {
    public required Guid Id { get; init; }
    public required bool Added { get; init; }
}

/// <summary>A name with something due: messages no worker was lost with, some lost with one, some with more.</summary>
[SqlRecord]
internal sealed partial record DueName {
    public required string Name { get; init; }
    public required bool Fresh { get; init; }
    public required bool Suspect { get; init; }
    public required bool Alone { get; init; }
}

internal static class MessageStates {
    public const string Waiting = "waiting";
    public const string Blocked = "blocked";
    public const string Running = "running";
    public const string Dead = "dead";
}
