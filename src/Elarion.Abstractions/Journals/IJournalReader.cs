using Elarion.Abstractions.Hosting;

namespace Elarion.Abstractions.Journals;

/// <summary>
/// Reads a journal as a stream (ADR-0275): from a position on, and then what is appended. It keeps no position; the caller
/// does. A handler that works on every entry once is a consumer (<see cref="ConsumeJournalAttribute"/>) instead.
/// </summary>
/// <remarks>
/// Every node answers the same entries under the same numbers, so a reader goes on at another one. It gets the entries of
/// its tenant, in no tenant those of none, and in the system scope all.
/// </remarks>
/// <example>
/// <code>
/// [Operation]
/// public sealed class WatchOrder(IJournalReader&lt;OrderEntry&gt; orders) : IStreamHandler&lt;WatchOrder.Query, JournalItem&lt;OrderUpdate&gt;&gt; {
///     public sealed record Query(Guid OrderId, long? After) : IQuery;
///
///     public ValueTask&lt;Result&lt;IAsyncEnumerable&lt;JournalItem&lt;OrderUpdate&gt;&gt;&gt;&gt; HandleAsync(Query query, CancellationToken ct) {
///         return orders.ReadAsync(new JournalReadOptions { Key = query.OrderId.ToString(), After = query.After }, ToUpdate, ct);
///     }
/// }
/// </code>
/// </example>
/// <typeparam name="T">The journal's type, a class with <see cref="JournalAttribute"/>.</typeparam>
[UsesCapability(ElarionCapability.Journals)]
public interface IJournalReader<T> where T : class {
    /// <summary>
    /// Fixes where the stream starts and answers it. What is appended after the call returns is in it, so a caller that then
    /// loads the state misses nothing.
    /// </summary>
    /// <param name="options">What to read, and from where.</param>
    /// <param name="select">What the stream answers for an entry, or <see langword="null"/> to pass over it.</param>
    /// <param name="ct">Cancels the call. The enumeration has a token of its own.</param>
    /// <returns>
    /// The stream, which ends only when the host stops, or a conflict with the code
    /// <see cref="JournalReadErrors.PositionLost"/>: load the state and read without a position. The enumeration throws an
    /// <see cref="InvalidOperationException"/> when entries went before it read them.
    /// </returns>
    /// <exception cref="ArgumentException">The options name a key, and the journal has none.</exception>
    ValueTask<Result<IAsyncEnumerable<JournalItem<TItem>>>> ReadAsync<TItem>(JournalReadOptions options, Func<T, TItem?> select,
        CancellationToken ct = default) where TItem : class;

    /// <summary>As the other overload, with the entries themselves.</summary>
    ValueTask<Result<IAsyncEnumerable<JournalItem<T>>>> ReadAsync(JournalReadOptions options, CancellationToken ct = default) {
        return ReadAsync(options, static entry => entry, ct);
    }
}

/// <summary>What <see cref="IJournalReader{T}"/> reads.</summary>
public sealed record JournalReadOptions {
    /// <summary>The key whose entries are read, as text; <see langword="null"/> for every key.</summary>
    public string? Key { get; init; }

    /// <summary>The number of the last entry the caller has (<see cref="JournalItem{T}.Number"/>); the next one follows it.</summary>
    public long? After { get; init; }

    /// <summary>Where to start without <see cref="After"/>.</summary>
    public JournalStart Start { get; init; }
}

/// <summary>What a stream of a journal answers: an entry, or only how far the stream is.</summary>
/// <remarks>
/// The first item has no value, and others follow from time to time while entries pass that are not for the reader. A reader
/// that keeps their number does not fall behind what the journal keeps when nothing happens to its key.
/// </remarks>
/// <param name="Number">The number up to which the reader has everything.</param>
/// <param name="Value">The entry, or what was made of it; <see langword="null"/> when the item only says where the stream is.</param>
public readonly record struct JournalItem<T>(long Number, T? Value) where T : class;

/// <summary>The errors of <see cref="IJournalReader{T}"/>.</summary>
public static class JournalReadErrors {
    /// <summary>
    /// The entries behind the position are gone, or the journal never came that far, as after its database was replaced.
    /// </summary>
    public const string PositionLost = "journal.position_lost";
}
