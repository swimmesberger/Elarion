namespace Elarion.Sql;

/// <summary>
/// The answer of <c>InsertOrGetAsync</c> (ADR-0173): the row as stored, and whether this call inserted it or found it
/// already there.
/// </summary>
/// <typeparam name="T">The record.</typeparam>
/// <param name="Row">The row as stored: the inserted row, or the row that already had the key.</param>
/// <param name="Inserted">Whether this call inserted the row.</param>
public readonly record struct SqlInsertOrGet<T>(T Row, bool Inserted);
