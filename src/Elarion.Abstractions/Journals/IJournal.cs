using Elarion.Abstractions.Hosting;

namespace Elarion.Abstractions.Journals;

/// <summary>Appends the entries of one journal (ADR-0275).</summary>
/// <remarks>
/// An entry is written on the scope's SQL session, so it commits or rolls back with the caller's other writes. It gets its
/// number after the commit.
/// </remarks>
/// <typeparam name="T">The journal's type, a class with <see cref="JournalAttribute"/>.</typeparam>
[UsesCapability(ElarionCapability.Journals)]
public interface IJournal<in T> where T : class {
    /// <summary>Appends <paramref name="entry"/>.</summary>
    /// <remarks>
    /// It holds a lock on the entry's key until the transaction ends. Transactions that append to several keys take them in
    /// one order, or one of two that wait for each other fails with a deadlock and runs again.
    /// </remarks>
    /// <returns>The entry's id.</returns>
    /// <exception cref="ArgumentException">The type of <paramref name="entry"/> is no entry of the journal.</exception>
    ValueTask<Guid> AppendAsync(T entry, CancellationToken ct = default);

    /// <summary>
    /// Appends many entries in one statement; those of one key keep their order. One with many keys makes other appends to the
    /// journal wait until its transaction ends.
    /// </summary>
    /// <exception cref="ArgumentException">The type of an entry is no entry of the journal.</exception>
    ValueTask AppendManyAsync(IReadOnlyCollection<T> entries, CancellationToken ct = default);
}
