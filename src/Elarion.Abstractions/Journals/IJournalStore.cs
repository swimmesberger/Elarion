using Elarion.Abstractions.Hosting;

namespace Elarion.Abstractions.Journals;

/// <summary>
/// The untyped side of the journal (ADR-0275), for a package that builds a layer on it. A call runs on the scope's SQL
/// session.
/// </summary>
/// <remarks>
/// Where the host keeps a store per tenant, a call works on the store of the scope's tenant, and one in no tenant on the
/// application's own.
/// </remarks>
[UsesCapability(ElarionCapability.Journals)]
public interface IJournalStore {
    /// <summary>
    /// Appends entries to the journal <paramref name="journal"/>, which a registered <see cref="JournalDescriptor"/> names;
    /// those of one key keep their order.
    /// </summary>
    ValueTask AppendAsync(string journal, IReadOnlyList<NewEntry> entries, CancellationToken ct = default);

    /// <summary>Reads a stored entry back as the type its name stands for (<see cref="JournalDescriptor.Entries"/>).</summary>
    /// <exception cref="InvalidOperationException">The journal has no entry type of that name.</exception>
    object Read(string journal, StoredEntry entry);
}

/// <summary>An entry a layer appends.</summary>
public sealed record NewEntry {
    /// <summary>Its id.</summary>
    public required Guid Id { get; init; }

    /// <summary>The name that says what it is.</summary>
    public required string Name { get; init; }

    /// <summary>What a consumer reads.</summary>
    public required string Body { get; init; }

    /// <summary>Its key, or <see langword="null"/> for an entry without an order.</summary>
    public string? Key { get; init; }
}

/// <summary>An entry as a consumer reads it.</summary>
public sealed record StoredEntry {
    /// <summary>Its id.</summary>
    public required Guid Id { get; init; }

    /// <summary>
    /// The id this consumer handles it under (<see cref="Queues.IMessageContext.Id"/>), made from the consumer's name and
    /// <see cref="Id"/>.
    /// </summary>
    public required Guid MessageId { get; init; }

    /// <summary>
    /// Its number in the journal, or <see langword="null"/> when it comes from the consumer's private queue.
    /// </summary>
    public long? Number { get; init; }

    /// <summary>The name it was appended under.</summary>
    public required string Name { get; init; }

    /// <summary>What it says.</summary>
    public required string Body { get; init; }

    /// <summary>Its key, or <see langword="null"/>.</summary>
    public string? Key { get; init; }

    /// <summary>When it was appended.</summary>
    public required DateTimeOffset AppendedAt { get; init; }

    /// <summary>The W3C trace parent of the append, or <see langword="null"/>.</summary>
    public string? TraceParent { get; init; }
}
