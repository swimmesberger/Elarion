using Elarion.Abstractions.Hosting;

namespace Elarion.Abstractions.Journals;

/// <summary>What an operator sees of the consumers of the journals, and does to them (ADR-0275).</summary>
/// <remarks>
/// A consumer is the store's: on one database it reads the entries of every tenant. Where the host keeps a store per tenant, a
/// call works on the store of the scope's tenant, and one in no tenant on the application's own. What failed is in the
/// consumer's private queue (<see cref="JournalConsumerInfo.PrivateQueue"/>), where <see cref="Queues.IQueueControl"/> and
/// <see cref="Queues.IQueueStore"/> find it.
/// </remarks>
[UsesCapability(ElarionCapability.Journals)]
public interface IJournalControl {
    /// <summary>Every consumer the store knows, by journal and name.</summary>
    ValueTask<IReadOnlyList<JournalConsumerInfo>> ListAsync(CancellationToken ct = default);

    /// <summary>
    /// Gives the consumer no entry any more, on any node, until <see cref="ResumeAsync"/>. A running call goes on, and what is
    /// in its private queue does too.
    /// </summary>
    /// <returns>Whether there is such a consumer.</returns>
    ValueTask<bool> PauseAsync(string consumer, string? note = null, CancellationToken ct = default);

    /// <summary>
    /// Ends the pause and the holds of the consumer, and lets one that lost entries go on behind them.
    /// </summary>
    /// <returns>Whether there is such a consumer.</returns>
    ValueTask<bool> ResumeAsync(string consumer, CancellationToken ct = default);

    /// <summary>
    /// Lets the consumer read again from the oldest entry the journal keeps, or go on from its end. What is in its private
    /// queue, dead messages too, is removed in the same transaction. A paused consumer stays paused.
    /// </summary>
    /// <remarks>
    /// The entries get the ids they had (<see cref="Queues.IMessageContext.Id"/>). What the handler wrote stays: a read model
    /// is emptied in the same transaction.
    /// </remarks>
    /// <returns>Whether there is such a consumer.</returns>
    ValueTask<bool> ResetAsync(string consumer, JournalStart start, CancellationToken ct = default);
}

/// <summary>One consumer at one moment.</summary>
public sealed record JournalConsumerInfo {
    /// <summary>Its name.</summary>
    public required string Name { get; init; }

    /// <summary>The journal it reads.</summary>
    public required string Journal { get; init; }

    /// <summary>Whether this application has a handler for it.</summary>
    public required bool IsConsumed { get; init; }

    /// <summary>Its position: every entry up to this number is done with, or is in its private queue.</summary>
    public required long Position { get; init; }

    /// <summary>The number of the journal's last entry. An entry gets it from a worker soon after its commit, and does not count before.</summary>
    public required long End { get; init; }

    /// <summary>How far the position is from the end, in entries of the journal.</summary>
    public long Behind => Math.Max(0, End - Position);

    /// <summary>The queue what failed is in.</summary>
    public string PrivateQueue => JournalConsumerDescriptor.PrivateQueuePrefix + Name;

    /// <summary>The entries in its private queue that wait for their next attempt, or behind another one of their key.</summary>
    public required long Waiting { get; init; }

    /// <summary>The dead entries in its private queue.</summary>
    public required long Dead { get; init; }

    /// <summary>When it was paused, or <see langword="null"/>.</summary>
    public DateTimeOffset? PausedAt { get; init; }

    /// <summary>What the pause said.</summary>
    public string? PauseNote { get; init; }

    /// <summary>
    /// Until when some of its entries wait, because its handler asked to wait or failed for one after the other;
    /// <see langword="null"/> when none does.
    /// </summary>
    public DateTimeOffset? HeldUntil { get; init; }

    /// <summary>Why they wait.</summary>
    public string? HoldReason { get; init; }

    /// <summary>
    /// The first number of the entries that went before it read them; it stands still until <see cref="IJournalControl.ResumeAsync"/>
    /// or a reset. <see langword="null"/> when it lost none.
    /// </summary>
    public long? LostFrom { get; init; }

    /// <summary>The last number of the entries it lost.</summary>
    public long? LostTo { get; init; }
}
