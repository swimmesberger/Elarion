namespace Elarion.Abstractions.Queues;

/// <summary>
/// The untyped side of the queue (ADR-0268, point 11), for a package that builds a layer on it. Every call runs on the
/// scope's SQL session.
/// </summary>
public interface IQueueStore {
    /// <summary>Writes a message under an id of the caller.</summary>
    ValueTask EnqueueAsync(StoredMessage message, CancellationToken ct = default);

    /// <summary>What the queue knows of the messages; one that is done or was never there is left out.</summary>
    ValueTask<IReadOnlyList<MessageInfo>> FindAsync(IReadOnlyCollection<Guid> ids, CancellationToken ct = default);

    /// <summary>Changes when a waiting message is due.</summary>
    ValueTask<MessageChange> MoveAsync(Guid id, DateTimeOffset dueAt, CancellationToken ct = default);

    /// <summary>Takes a waiting or dead message out of the queue.</summary>
    ValueTask<MessageChange> CancelAsync(Guid id, CancellationToken ct = default);

    /// <summary>Sends a dead message again, with all its attempts.</summary>
    ValueTask<MessageChange> RetryAsync(Guid id, CancellationToken ct = default);
}

/// <summary>A message as the queue stores it.</summary>
public sealed record StoredMessage {
    /// <summary>Its id.</summary>
    public required Guid Id { get; init; }

    /// <summary>The name its handler is registered under.</summary>
    public required string Name { get; init; }

    /// <summary>What the handler reads, as the layer or the generated code wrote it.</summary>
    public required string Body { get; init; }

    /// <summary>When it is due; now when it is <see langword="null"/>.</summary>
    public DateTimeOffset? DueAt { get; init; }
}

/// <summary>What the queue knows of a message.</summary>
/// <param name="Id">Its id.</param>
/// <param name="State">What it does.</param>
/// <param name="DueAt">When it is due.</param>
/// <param name="Attempts">The attempts counted so far.</param>
/// <param name="Error">The text of the last failure.</param>
public sealed record MessageInfo(Guid Id, MessageState State, DateTimeOffset DueAt, int Attempts, string? Error);

/// <summary>The states of a message; one that is done is deleted and has none.</summary>
public enum MessageState {
    /// <summary>It waits until it is due and a worker is free.</summary>
    Waiting,

    /// <summary>A worker handles it.</summary>
    Running,

    /// <summary>It is not tried again until someone says so.</summary>
    Dead
}

/// <summary>What became of a change to a message.</summary>
public enum MessageChange {
    /// <summary>It was made.</summary>
    Made,

    /// <summary>A worker handles the message, so nothing was changed.</summary>
    Running,

    /// <summary>The message is in no state the change applies to: done, never there, or waiting where a dead one was meant.</summary>
    NotApplicable
}

/// <summary>The end of a message, as <see cref="QueueHandlerDescriptor.EndedAsync"/> gets it.</summary>
/// <param name="Id">The message's id.</param>
/// <param name="Name">The name it was stored under.</param>
/// <param name="Outcome">How it ended.</param>
/// <param name="Attempts">The attempts it took.</param>
/// <param name="Error">The text of its failure, when it is dead.</param>
public sealed record MessageEnd(Guid Id, string Name, MessageOutcome Outcome, int Attempts, string? Error);

/// <summary>How a message ended.</summary>
public enum MessageOutcome {
    /// <summary>Its handler succeeded.</summary>
    Done,

    /// <summary>Its attempts are used up or its error allows no retry.</summary>
    Dead,

    /// <summary>Its last attempt died with its worker, so no handler saw the end.</summary>
    WorkerLost,

    /// <summary>Someone took it out of the queue.</summary>
    Cancelled
}
