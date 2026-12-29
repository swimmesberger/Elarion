using Elarion.Abstractions.Hosting;

namespace Elarion.Abstractions.Queues;

/// <summary>What an operator sees of the queues, and does to them (ADR-0275, point 9).</summary>
/// <remarks>
/// A queue is the store's: on one database it holds the messages of every tenant, so a pause or a hold stops them all. Where
/// the host keeps a store per tenant, a call works on the store of the scope's tenant, and one in no tenant on the
/// application's own.
/// </remarks>
[UsesCapability(ElarionCapability.Queues)]
public interface IQueueControl {
    /// <summary>Every queue this application consumes, and every other one that has messages, by name.</summary>
    ValueTask<IReadOnlyList<QueueInfo>> ListAsync(CancellationToken ct = default);

    /// <summary>
    /// Starts no message of the queue any more, on any node, until <see cref="ResumeAsync"/>. A running one goes on, and a
    /// claim that began before the pause committed may still start its messages.
    /// </summary>
    ValueTask PauseAsync(string queue, string? note = null, CancellationToken ct = default);

    /// <summary>Ends the pause and the hold of the queue, and answers whether it had one.</summary>
    ValueTask<bool> ResumeAsync(string queue, CancellationToken ct = default);

    /// <summary>
    /// Starts no message of the queue until <paramref name="until"/>, because the system it calls is busy. A longer hold
    /// stays.
    /// </summary>
    ValueTask HoldAsync(string queue, DateTimeOffset until, string? reason = null, CancellationToken ct = default);

    /// <summary>
    /// Starts no message of one key of the queue until <paramref name="until"/>, on any node, because the system that key stands for
    /// is away; all others go on (ADR-0314). A longer hold stays. It is written on the scope's SQL session, so a handler holds its
    /// key in the transaction that stores what it learned.
    /// </summary>
    /// <remarks>
    /// It is not a failure: the messages that wait use up no attempt, and expire when their time is over. For a queue declared with
    /// <see cref="QueueAttribute"/>, <paramref name="key"/> is the value of its key member, in the tenant of the scope; for the
    /// messages of a layer it is the key they are stored with (<see cref="StoredMessage.Key"/>).
    /// </remarks>
    /// <example>
    /// <code>
    /// // [Queue("orders.export", Key = nameof(CustomerId))]
    /// await control.HoldKeyAsync("orders.export", message.CustomerId, time.GetUtcNow().AddMinutes(5), "Their API is down.", ct);
    /// return AppError.Internal("The customer's API did not answer.");
    /// </code>
    /// </example>
    /// <exception cref="InvalidOperationException">The messages of the queue have no key.</exception>
    ValueTask HoldKeyAsync(string queue, MessageKey key, DateTimeOffset until, string? reason = null, CancellationToken ct = default);

    /// <summary>Ends the hold of a key, and answers whether it had one.</summary>
    ValueTask<bool> ResumeKeyAsync(string queue, MessageKey key, CancellationToken ct = default);

    /// <summary>Those of <paramref name="keys"/> that are held now.</summary>
    ValueTask<IReadOnlyList<HeldKey>> FindHeldKeysAsync(string queue, IReadOnlyCollection<MessageKey> keys, CancellationToken ct = default);

    /// <summary>The dead messages of the queue, the oldest first, after <paramref name="after"/> when it is given.</summary>
    ValueTask<IReadOnlyList<DeadMessageInfo>> ListDeadAsync(string queue, int count = 100, Guid? after = null, CancellationToken ct = default);

    /// <summary>One dead message, or <see langword="null"/> when no message of the id is dead.</summary>
    ValueTask<DeadMessageInfo?> FindDeadAsync(Guid id, CancellationToken ct = default);
}

/// <summary>One queue at one moment.</summary>
public sealed record QueueInfo {
    /// <summary>Its name.</summary>
    public required string Queue { get; init; }

    /// <summary>Whether this application has a consumer for it.</summary>
    public required bool IsConsumed { get; init; }

    /// <summary>The messages that wait, due or not.</summary>
    public required long Waiting { get; init; }

    /// <summary>The messages that wait behind another one of their key.</summary>
    public required long Blocked { get; init; }

    /// <summary>Those of <see cref="Blocked"/> whose key stands still because its first message is dead.</summary>
    public required long BehindDead { get; init; }

    /// <summary>The messages a worker handles.</summary>
    public required long Running { get; init; }

    /// <summary>The dead messages.</summary>
    public required long Dead { get; init; }

    /// <summary>When the waiting message that is due the longest was due; <see langword="null"/> when none is due.</summary>
    public DateTimeOffset? OldestDueAt { get; init; }

    /// <summary>When it was paused, or <see langword="null"/>.</summary>
    public DateTimeOffset? PausedAt { get; init; }

    /// <summary>What the pause said.</summary>
    public string? PauseNote { get; init; }

    /// <summary>When its hold ends, or <see langword="null"/> without one.</summary>
    public DateTimeOffset? HeldUntil { get; init; }

    /// <summary>What the hold said.</summary>
    public string? HoldReason { get; init; }

    /// <summary>How many of its keys are held (<see cref="IQueueControl.HoldKeyAsync"/>).</summary>
    public required long HeldKeys { get; init; }
}

/// <summary>A key whose messages wait until a time.</summary>
/// <param name="Key">The key, as it was asked for.</param>
/// <param name="Until">When the hold ends.</param>
/// <param name="Reason">What the hold said.</param>
public sealed record HeldKey(MessageKey Key, DateTimeOffset Until, string? Reason);

/// <summary>A dead message, as an operator reads it.</summary>
public sealed record DeadMessageInfo {
    /// <summary>What the queue knows of it, with the error it failed with.</summary>
    public required MessageInfo Message { get; init; }

    /// <summary>What its handler reads.</summary>
    public required string Body { get; init; }
}
