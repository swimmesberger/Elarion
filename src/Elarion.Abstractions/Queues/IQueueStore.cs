using Elarion.Abstractions.Hosting;

namespace Elarion.Abstractions.Queues;

/// <summary>
/// The untyped side of the queue (ADR-0275, point 11), for a package that builds a layer on it. Every call runs on the
/// scope's SQL session, and one in a tenant finds the messages of that tenant only.
/// </summary>
/// <remarks>
/// Where the host keeps a store per tenant, a call works on the store of the scope's tenant, and one in no tenant on the
/// application's own.
/// </remarks>
[UsesCapability(ElarionCapability.Queues)]
public interface IQueueStore {
    /// <summary>Writes a message under an id of the caller.</summary>
    ValueTask<EnqueuedMessage> EnqueueAsync(StoredMessage message, CancellationToken ct = default);

    /// <summary>
    /// Writes several messages in one statement; not for messages of which one waits at most
    /// (<see cref="StoredMessage.OneWaiting"/>). One whose id a stored message has is passed over, so a layer that makes the
    /// ids of what it sends on may send it twice.
    /// </summary>
    ValueTask EnqueueManyAsync(IReadOnlyList<StoredMessage> messages, CancellationToken ct = default);

    /// <summary>
    /// Writes a message of which one waits at most (<see cref="StoredMessage.OneWaiting"/>), or merges it into the waiting
    /// one, which takes the new due time and all its attempts.
    /// </summary>
    /// <param name="message">The new message.</param>
    /// <param name="merge">Makes the body from the waiting message's; called again when another send was faster.</param>
    /// <param name="ct">A token to cancel the call.</param>
    ValueTask<EnqueuedMessage> MergeAsync(StoredMessage message, Func<string, string> merge, CancellationToken ct = default);

    /// <summary>What the queue knows of the messages; one that is done or was never there is left out.</summary>
    ValueTask<IReadOnlyList<MessageInfo>> FindAsync(IReadOnlyCollection<Guid> ids, CancellationToken ct = default);

    /// <summary>
    /// What the queue knows of the messages of <paramref name="name"/>, or of a former name of its consumer, with
    /// <paramref name="key"/>: those that wait, run or are dead, the one due first in front.
    /// </summary>
    ValueTask<IReadOnlyList<MessageInfo>> FindAsync(string name, string key, CancellationToken ct = default);

    /// <summary>
    /// What <see cref="FindAsync(string, string, CancellationToken)"/> answers, and it stays true until the caller's transaction
    /// ends: no worker starts one that waits, and one that runs goes on, but neither ends nor is taken over before. For a layer
    /// that decides from it what to do with something of its own.
    /// </summary>
    /// <exception cref="InvalidOperationException">No transaction is open, which would keep the messages.</exception>
    ValueTask<IReadOnlyList<MessageInfo>> LockAsync(string name, string key, CancellationToken ct = default);

    /// <summary>
    /// Which of <paramref name="keys"/> have a message of <paramref name="name"/>, or of a former name of its consumer, that
    /// waits, runs or is dead.
    /// </summary>
    ValueTask<IReadOnlyCollection<string>> FindKeysAsync(string name, IReadOnlyCollection<string> keys, CancellationToken ct = default);

    /// <summary>The messages <paramref name="filter"/> names, the newest first: in the falling order of their ids.</summary>
    ValueTask<IReadOnlyList<MessageInfo>> ListAsync(MessageFilter filter, CancellationToken ct = default);

    /// <summary>How many messages <paramref name="filter"/> names, by name, queue and state.</summary>
    ValueTask<IReadOnlyList<MessageCount>> CountAsync(MessageFilter filter, CancellationToken ct = default);

    /// <summary>
    /// Changes the body of a waiting message and nothing else of it.
    /// </summary>
    /// <param name="id">The message.</param>
    /// <param name="change">Makes the new body from the one that waits.</param>
    /// <param name="ct">A token to cancel the call.</param>
    ValueTask<MessageChange> RewriteAsync(Guid id, Func<string, string> change, CancellationToken ct = default);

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

    /// <summary>
    /// Takes a waiting message out of the queue, and leaves one that runs (<see cref="MessageChange.Running"/>) or is dead
    /// alone.
    /// </summary>
    ValueTask<MessageChange> CancelWaitingAsync(Guid id, CancellationToken ct = default);

    /// <summary>Takes a dead message out of the queue as <see cref="CancelAsync"/> does, and leaves every other one alone.</summary>
    ValueTask<MessageChange> CancelDeadAsync(Guid id, CancellationToken ct = default);

    /// <summary>
    /// Takes every message of <paramref name="name"/>, and of the former names of its consumer, out of the queue, whatever its
    /// state. A handler that runs one goes on, but its transaction does not commit any more.
    /// </summary>
    /// <returns>How many there were.</returns>
    ValueTask<int> RemoveAllAsync(string name, CancellationToken ct = default);

    /// <summary>Sends a dead message again, with all its attempts. It does not expire any more.</summary>
    ValueTask<MessageChange> RetryAsync(Guid id, CancellationToken ct = default);

    /// <summary>
    /// Gives due messages of <paramref name="name"/>, whose consumer is outside the application
    /// (<see cref="QueueHandlerDescriptor.Outside"/>), to <paramref name="takenBy"/>, in the order in which a handler would get them.
    /// Nobody else gets one until its time is over. It gives none while the queue is paused, and never waits for another
    /// transaction: while one sends to a key or takes from it, the answer may leave the messages of the key out.
    /// </summary>
    /// <remarks>
    /// What is over for the key, or at the head of the queue, ends first: messages that expired, and taken ones whose time is
    /// over (<see cref="MessageOutcome.Expired"/>, <see cref="MessageOutcome.WorkerLost"/>).
    /// </remarks>
    /// <param name="name">The name of the messages, or a former one.</param>
    /// <param name="takenBy">Who takes them: a name of the layer's, the same in every later call about them.</param>
    /// <param name="options">How many, of which key as it is stored, and for how long.</param>
    /// <param name="ct">A token to cancel the call.</param>
    /// <exception cref="InvalidOperationException">The host composes no consumer of the name that is outside the application.</exception>
    ValueTask<IReadOnlyList<TakenMessage>> TakeAsync(string name, string takenBy, TakeOptions options, CancellationToken ct = default);

    /// <summary>
    /// The messages of <paramref name="name"/> that <paramref name="takenBy"/> has taken and not reported, the one taken first in
    /// front. One whose time is over is among them until the queue takes it back.
    /// </summary>
    /// <param name="name">The name of the messages, or a former one.</param>
    /// <param name="takenBy">Who took them.</param>
    /// <param name="key">Only those of this key, as it is stored.</param>
    /// <param name="ct">A token to cancel the call.</param>
    ValueTask<IReadOnlyList<TakenMessage>> ListTakenAsync(string name, string takenBy, string? key = null, CancellationToken ct = default);

    /// <summary>Lets <paramref name="takenBy"/> keep a message it took until <paramref name="time"/> from now.</summary>
    /// <returns>
    /// <see cref="QueueErrors.NotTaken"/> when it does not have the message, <see cref="QueueErrors.Cancelled"/> when someone cancelled it.
    /// </returns>
    ValueTask<Result> ExtendAsync(Guid id, string takenBy, TimeSpan time, CancellationToken ct = default);

    /// <summary>
    /// Ends a message that <paramref name="takenBy"/> took: as done, or by <paramref name="error"/> as if a handler had answered
    /// it, so it waits for its next attempt, is postponed or is dead.
    /// </summary>
    /// <returns><see cref="QueueErrors.NotTaken"/> when it does not have the message; nothing changed then.</returns>
    ValueTask<Result> EndTakenAsync(Guid id, string takenBy, AppError? error = null, CancellationToken ct = default);

    /// <summary>
    /// The first message of each of <paramref name="keys"/>, which are in order: the one that runs, is taken or is dead before its
    /// others, or else the one that is next. A key without a message is left out, and one that expired does not count.
    /// </summary>
    /// <param name="name">The name of the messages, or a former one.</param>
    /// <param name="keys">The keys as they are stored.</param>
    /// <param name="ct">A token to cancel the call.</param>
    ValueTask<IReadOnlyList<MessageInfo>> PeekAsync(string name, IReadOnlyCollection<string> keys, CancellationToken ct = default);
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

    /// <summary>
    /// Until when it may begin, later than <see cref="DueAt"/>; it never expires when it is <see langword="null"/>. What
    /// <see cref="QueueHandlerDescriptor.Expires"/> says holds for the messages of <see cref="IQueue{T}"/> only.
    /// </summary>
    public DateTimeOffset? ExpiresAt { get; init; }

    /// <summary>Its key across all queues, or <see langword="null"/>: two messages of one key never run at the same time.</summary>
    public string? Key { get; init; }

    /// <summary>Whether the messages of its key run in the order of their commits.</summary>
    public bool InOrder { get; init; }

    /// <summary>Whether the later messages of its key go on when it is dead.</summary>
    public bool ContinueAfterFailure { get; init; }

    /// <summary>Whether it is the only one of its name and key that waits, and what the send does with another.</summary>
    public OneWaiting OneWaiting { get; init; }

    /// <summary>
    /// The tenant it belongs to, for a layer that writes it in no tenant or in the system scope; the caller's when it is
    /// <see langword="null"/>. A caller in a tenant cannot name another one, and neither can one without a tenant where each tenant
    /// has a store of its own.
    /// </summary>
    public string? TenantId { get; init; }

    /// <summary>
    /// The W3C trace parent its handling continues, for a layer that sends it on for someone else; the current activity when it
    /// is <see langword="null"/>.
    /// </summary>
    public string? TraceParent { get; init; }

    /// <summary>
    /// What the message failed with before it was sent, for a layer that tried it itself. By the rules an error of a handler
    /// has, it waits for its next attempt (<see cref="DueAt"/> does not count) or is dead at once. Not together with
    /// <see cref="OneWaiting"/>.
    /// </summary>
    public AppError? Failure { get; init; }

    /// <summary>The attempts <see cref="Failure"/> took; with as many as its consumer allows the message is dead.</summary>
    public int FailedAttempts { get; init; } = 1;
}

/// <summary>Which messages a list or a count is about; a part that is not set leaves none out.</summary>
public sealed record MessageFilter {
    /// <summary>What their names start with: a layer's own prefix.</summary>
    public string? NamePrefix { get; init; }

    /// <summary>What their names do not start with: the prefix of a layer that shows its messages itself.</summary>
    public string? ExceptNamePrefix { get; init; }

    /// <summary>Their names, former ones too.</summary>
    public IReadOnlyCollection<string>? Names { get; init; }

    /// <summary>Their queue.</summary>
    public string? Queue { get; init; }

    /// <summary>Their key.</summary>
    public string? Key { get; init; }

    /// <summary>Their states.</summary>
    public IReadOnlyCollection<MessageState>? States { get; init; }

    /// <summary>Only those with a smaller id, for the page after a list's last message; a count ignores it.</summary>
    public Guid? Before { get; init; }

    /// <summary>
    /// Only those with a greater id, for the page before a list's first message: the list answers the ones next to it, still
    /// the newest first. A count ignores it.
    /// </summary>
    public Guid? After { get; init; }

    /// <summary>The most messages a list answers; a count ignores it.</summary>
    public int Limit { get; init; } = 100;
}

/// <summary>The messages of one name, queue and state.</summary>
public sealed record MessageCount {
    /// <summary>The name they are stored under.</summary>
    public required string Name { get; init; }

    /// <summary>Their queue.</summary>
    public required string Queue { get; init; }

    /// <summary>Their state.</summary>
    public required MessageState State { get; init; }

    /// <summary>How many there are.</summary>
    public required long Messages { get; init; }

    /// <summary>When the one that is due the longest was due; <see langword="null"/> when none waits that is due.</summary>
    public DateTimeOffset? OldestDueAt { get; init; }
}

/// <summary>What the queue knows of a message.</summary>
public sealed record MessageInfo {
    /// <summary>Its id.</summary>
    public required Guid Id { get; init; }

    /// <summary>The name it is stored under.</summary>
    public required string Name { get; init; }

    /// <summary>The queue it waits in.</summary>
    public required string Queue { get; init; }

    /// <summary>Its key, or <see langword="null"/>.</summary>
    public string? Key { get; init; }

    /// <summary>What it does.</summary>
    public required MessageState State { get; init; }

    /// <summary>When it was sent.</summary>
    public required DateTimeOffset EnqueuedAt { get; init; }

    /// <summary>When it is due.</summary>
    public required DateTimeOffset DueAt { get; init; }

    /// <summary>The attempts counted so far.</summary>
    public required int Attempts { get; init; }

    /// <summary>When its last attempt began, or <see langword="null"/> before the first one.</summary>
    public DateTimeOffset? StartedAt { get; init; }

    /// <summary>The last failure.</summary>
    public AppError? Error { get; init; }

    /// <summary>How it was postponed, or <see langword="null"/> when no handler asked for it.</summary>
    public MessagePostponement? Postponement { get; init; }

    /// <summary>
    /// Since when no node that tried could read it, or <see langword="null"/>. It waits for one that can, and is dead after an
    /// hour (<see cref="QueueErrors.Unreadable"/>); <see cref="Error"/> says why it cannot be read.
    /// </summary>
    public DateTimeOffset? UnreadableSince { get; init; }

    /// <summary>Whether it runs and was asked to stop.</summary>
    public bool CancelRequested { get; init; }

    /// <summary>Until when it may begin, or <see langword="null"/> when it does not expire.</summary>
    public DateTimeOffset? ExpiresAt { get; init; }

    /// <summary>Who outside the application has it, or <see langword="null"/>. Its <see cref="State"/> is then <see cref="MessageState.Running"/>.</summary>
    public string? TakenBy { get; init; }

    /// <summary>Until when <see cref="TakenBy"/> has it.</summary>
    public DateTimeOffset? TakenUntil { get; init; }
}

/// <summary>That handlers of a message answered <see cref="AppError.RetryAfter(TimeSpan, string, bool)"/>.</summary>
public sealed record MessagePostponement {
    /// <summary>How often.</summary>
    public required int Count { get; init; }

    /// <summary>How long it was postponed in all.</summary>
    public required TimeSpan Total { get; init; }

    /// <summary>What the handler said, or <see langword="null"/> when the message has failed since.</summary>
    public string? Reason { get; init; }
}

/// <summary>The states of a message; one that is done is deleted and has none.</summary>
public enum MessageState {
    /// <summary>It waits until it is due and a worker is free.</summary>
    Waiting,

    /// <summary>It waits behind another message of its key in order.</summary>
    Blocked,

    /// <summary>A worker handles it, or a consumer outside the application has taken it.</summary>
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
    /// message. A consumer outside the application learns it when it asks for more time (<see cref="QueueErrors.Cancelled"/>). A
    /// success still ends it as done; after anything else it is cancelled and not tried again.
    /// </summary>
    Requested,

    /// <summary>The message is in no state the change applies to: done, never there, or waiting where a dead one was meant.</summary>
    NotApplicable,

    /// <summary>A newer message of its key waits, and only one may (<see cref="OneWaiting"/>).</summary>
    AnotherWaits
}

/// <summary>The end of a message, as <see cref="QueueHandlerDescriptor.EndedAsync"/> gets it.</summary>
public sealed record MessageEnd {
    /// <summary>The message's id.</summary>
    public required Guid Id { get; init; }

    /// <summary>The name it was stored under.</summary>
    public required string Name { get; init; }

    /// <summary>The queue it was in.</summary>
    public required string Queue { get; init; }

    /// <summary>Its key, as it was sent with, or <see langword="null"/>.</summary>
    public string? Key { get; init; }

    /// <summary>How it ended.</summary>
    public required MessageOutcome Outcome { get; init; }

    /// <summary>The attempts it took.</summary>
    public required int Attempts { get; init; }

    /// <summary>When it was due the last time.</summary>
    public required DateTimeOffset DueAt { get; init; }

    /// <summary>When its last attempt began, or <see langword="null"/> when it had none.</summary>
    public DateTimeOffset? StartedAt { get; init; }

    /// <summary>What it failed with when it is dead, lost or expired; else the last failure before its end, if it had one.</summary>
    public AppError? Error { get; init; }

    /// <summary>How it was postponed, or <see langword="null"/>.</summary>
    public MessagePostponement? Postponement { get; init; }

    /// <summary>
    /// What <see cref="QueueHandlerDescriptor.OpenAsync"/> answered, when a call of this process ended the message: a layer
    /// keeps there what its call learned. <see langword="null"/> after a cancel, or when another process ran the message.
    /// </summary>
    public object? Request { get; init; }
}

/// <summary>That a message waits again after a call, as <see cref="QueueHandlerDescriptor.WaitsAgainAsync"/> gets it.</summary>
public sealed record MessageWait {
    /// <summary>The message's id.</summary>
    public required Guid Id { get; init; }

    /// <summary>The name it is stored under.</summary>
    public required string Name { get; init; }

    /// <summary>The queue it is in.</summary>
    public required string Queue { get; init; }

    /// <summary>The attempts counted so far.</summary>
    public required int Attempts { get; init; }

    /// <summary>When it is due.</summary>
    public required DateTimeOffset DueAt { get; init; }

    /// <summary>What the handler answered, or why this node could not read the message (<see cref="QueueErrors.Unreadable"/>).</summary>
    public required AppError Error { get; init; }

    /// <summary>
    /// Whether no attempt was used up: the handler asked to wait, or this node could not read the message, so no handler ran.
    /// </summary>
    public required bool Postponed { get; init; }

    /// <summary>
    /// What <see cref="QueueHandlerDescriptor.OpenAsync"/> answered, when a call of this process ended the message: a layer
    /// keeps there what its call learned. <see langword="null"/> after a cancel, or when another process ran the message.
    /// </summary>
    public object? Request { get; init; }
}

/// <summary>How a message ended.</summary>
public enum MessageOutcome {
    /// <summary>Its handler succeeded.</summary>
    Done,

    /// <summary>Its attempts are used up or its error allows no retry.</summary>
    Dead,

    /// <summary>
    /// Its last attempt was cut off and it is not to run again: its worker died, or stopped with a message that does not run
    /// again (<see cref="QueueHandlerDescriptor.RunsAgainWhenLost"/>), or a consumer outside the application did not report in
    /// time. No handler saw the end.
    /// </summary>
    WorkerLost,

    /// <summary>Someone took it out of the queue.</summary>
    Cancelled,

    /// <summary>It would have waited again while a newer one of its key waited, and only one may (<see cref="OneWaiting"/>).</summary>
    Superseded,

    /// <summary>It did not begin in time (<see cref="StoredMessage.ExpiresAt"/>), so it is gone. It never holds its key back.</summary>
    Expired
}
