namespace Elarion.Sql;

/// <summary>
/// What a run with one transaction per item did with its items: <c>RunEachInTransactionAsync</c> on the unit of work
/// (<see cref="UnitOfWorkEachInTransactionExtensions"/>) or on an EF Core context.
/// </summary>
public readonly record struct EachInTransactionResult {
    /// <summary>Items whose work returned <see langword="true"/> and whose transaction committed.</summary>
    public required int Committed { get; init; }

    /// <summary>Items whose work returned <see langword="false"/>; their transaction rolled back.</summary>
    public required int Skipped { get; init; }

    /// <summary>Items whose work or commit threw; their transaction rolled back and the failure was logged.</summary>
    public required int Failed { get; init; }

    /// <summary>Every item the run reached.</summary>
    public int Total => Committed + Skipped + Failed;
}
