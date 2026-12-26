namespace Elarion.Abstractions.Queues;

/// <summary>
/// The untyped side of the queue (ADR-0268, point 11), for a package that builds a layer on it. Every call runs on the
/// scope's SQL session, and one in a tenant finds the messages of that tenant only.
/// </summary>
/// <remarks>
/// Where the host keeps a store per tenant, a call works on the store of the scope's tenant, and one in no tenant on the
/// application's own.
/// </remarks>
public interface IQueueStore {
    /// <summary>Writes a message under an id of the caller.</summary>
    ValueTask<EnqueuedMessage> EnqueueAsync(StoredMessage message, CancellationToken ct = default);

    /// <summary>What the queue knows of the messages; one that is done or was never there is left out.</summary>
    ValueTask<IReadOnlyList<MessageInfo>> FindAsync(IReadOnlyCollection<Guid> ids, CancellationToken ct = default);

    /// <summary>
    /// What the queue knows of the messages of <paramref name="name"/>, or of a former name of its consumer, with
    /// <paramref name="key"/>: those that wait, run or are dead, the one due first in front.
    /// </summary>
    ValueTask<IReadOnlyList<MessageInfo>> FindAsync(string name, string key, CancellationToken ct = default);

    /// <summary>Changes when a waiting message is due.</summary>
    ValueTask<MessageChange> MoveAsync(Guid id, DateTimeOffset dueAt, CancellationToken ct = default);

    /// <summary>
    /// Makes the waiting messages of <paramref name="name"/> with <paramref name="key"/> due at <paramref name="dueAt"/>; one
    /// that is due earlier stays as it is.
    /// </summary>
    /// <returns>Whether one waits.</returns>
    ValueTask<bool> BringForwardAsync(string name, string key, DateTimeOffset dueAt, CancellationToken ct = default);

    /// <summary>
    /// Takes a waiting or dead message out of the queue; the next one of its key in order goes on. One that runs is asked to
    /// stop (<see cref="MessageChange.Requested"/>).
    /// </summary>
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

    /// <summary>The queue it waits in, one of <see cref="QueueHandlerDescriptor.Queues"/>; the first of them when it is <see langword="null"/>.</summary>
    public string? Queue { get; init; }

    /// <summary>The role whose holder alone may handle it (<see cref="Coordination.IRoleLease"/>), or <see langword="null"/>.</summary>
    public string? Role { get; init; }

    /// <summary>What the handler reads, as the layer or the generated code wrote it.</summary>
    public required string Body { get; init; }

    /// <summary>When it is due; now when it is <see langword="null"/>.</summary>
    public DateTimeOffset? DueAt { get; init; }

    /// <summary>Its key across all queues, or <see langword="null"/>: two messages of one key never run at the same time.</summary>
    public string? Key { get; init; }

    /// <summary>Whether the messages of its key run in the order of their commits.</summary>
    public bool InOrder { get; init; }

    /// <summary>Whether the later messages of its key go on when it is dead.</summary>
    public bool ContinueAfterFailure { get; init; }

    /// <summary>Whether it is the only one of its name and key that waits, and what the send does with another.</summary>
    public OneWaiting OneWaiting { get; init; }
}

/// <summary>What the queue knows of a message.</summary>
/// <param name="Id">Its id.</param>
/// <param name="State">What it does.</param>
/// <param name="DueAt">When it is due.</param>
/// <param name="Attempts">The attempts counted so far.</param>
/// <param name="Error">The text of the last failure.</param>
/// <param name="CancelRequested">Whether it runs and was asked to stop.</param>
public sealed record MessageInfo(Guid Id, MessageState State, DateTimeOffset DueAt, int Attempts, string? Error, bool CancelRequested = false);

/// <summary>The states of a message; one that is done is deleted and has none.</summary>
public enum MessageState {
    /// <summary>It waits until it is due and a worker is free.</summary>
    Waiting,

    /// <summary>It waits behind another message of its key in order.</summary>
    Blocked,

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

    /// <summary>
    /// A worker handles the message, and was asked to stop: the handler's token is cancelled, unless a batch holds the
    /// message. A success still ends it as done; after anything else it is cancelled and not tried again.
    /// </summary>
    Requested,

    /// <summary>The message is in no state the change applies to: done, never there, or waiting where a dead one was meant.</summary>
    NotApplicable,

    /// <summary>A newer message of its key waits, and only one may (<see cref="OneWaiting"/>).</summary>
    AnotherWaits
}

/// <summary>The end of a message, as <see cref="QueueHandlerDescriptor.EndedAsync"/> gets it.</summary>
/// <param name="Id">The message's id.</param>
/// <param name="Name">The name it was stored under.</param>
/// <param name="Key">Its key, as it was sent with, or <see langword="null"/>.</param>
/// <param name="Outcome">How it ended.</param>
/// <param name="Attempts">The attempts it took.</param>
/// <param name="Error">The text of its failure, when it is dead.</param>
public sealed record MessageEnd(Guid Id, string Name, string? Key, MessageOutcome Outcome, int Attempts, string? Error);

/// <summary>How a message ended.</summary>
public enum MessageOutcome {
    /// <summary>Its handler succeeded.</summary>
    Done,

    /// <summary>Its attempts are used up or its error allows no retry.</summary>
    Dead,

    /// <summary>Its last attempt died with its worker, so no handler saw the end.</summary>
    WorkerLost,

    /// <summary>Someone took it out of the queue.</summary>
    Cancelled,

    /// <summary>It would have waited again while a newer one of its key waited, and only one may (<see cref="OneWaiting"/>).</summary>
    Superseded
}
