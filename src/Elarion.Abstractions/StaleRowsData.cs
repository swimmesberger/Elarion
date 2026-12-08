namespace Elarion.Abstractions;

/// <summary>
/// The data of the <c>concurrency.conflict</c> error of a write of many versioned rows that wrote none (ADR-0175): the
/// positions, in the rows the caller passed, of the rows another writer changed since they were read and of the rows
/// that are gone.
/// </summary>
public sealed record StaleRowsData {
    /// <summary>The zero-based positions of the rows whose stored version differs from the one they were read at.</summary>
    public required IReadOnlyList<int> Changed { get; init; }

    /// <summary>The zero-based positions of the rows no stored row has the key of.</summary>
    public required IReadOnlyList<int> Missing { get; init; }
}
