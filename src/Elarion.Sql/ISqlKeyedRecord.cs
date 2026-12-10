using System.Data.Common;

namespace Elarion.Sql;

/// <summary>
/// The contract a <see cref="SqlRecordAttribute">[SqlRecord]</see> type with a
/// <see cref="SqlKeyAttribute">[SqlKey]</see> implements (ADR-0137): how to take the key of a row and how to bind a
/// key and a row to a key statement. The generator implements it explicitly on the record's generated partial, so
/// none of these members appear on the record itself; the statement texts are constants on the generated mapper.
/// Application code never calls these members: it calls the generated key statements (<c>FindAsync</c>,
/// <c>UpdateAsync</c>, …) on <see cref="ISqlSession"/>.
/// </summary>
/// <typeparam name="TSelf">The record.</typeparam>
/// <typeparam name="TKey">The generated key type (<c>OrderSqlKey</c>), a struct so a key costs no allocation.</typeparam>
public interface ISqlKeyedRecord<TSelf, TKey> : ISqlRecord<TSelf>
    where TSelf : ISqlKeyedRecord<TSelf, TKey>
    where TKey : struct {
    /// <summary>Returns the key of <paramref name="row"/>.</summary>
    static abstract TKey KeyOf(TSelf row);

    /// <summary>Adds one typed parameter per key column, named like the column.</summary>
    static abstract void BindKey(DbCommand command, in TKey key);

    /// <summary>
    /// Adds the parameters of a whole-row update: every column that is not
    /// <see cref="SqlGeneratedAttribute">[SqlGenerated]</see>, and the key and version columns even when they
    /// are.
    /// </summary>
    static abstract void BindUpdateParameters(DbCommand command, TSelf row);

    /// <summary>
    /// The column a <see cref="SqlAssignment{TRecord}"/> with this index assigns, as SQL text names it (quoted where its
    /// name needs it, ADR-0185): a column that is neither part of
    /// the key, nor <see cref="SqlGeneratedAttribute">[SqlGenerated]</see>, nor the version. Throws
    /// <see cref="ArgumentOutOfRangeException"/> for an index the record does not have, so a partial update names
    /// generated columns only, never a caller's string.
    /// </summary>
    static abstract string AssignableColumn(int index);
}

/// <summary>
/// The contract a keyed <see cref="SqlRecordAttribute">[SqlRecord]</see> type with a
/// <see cref="SqlVersionAttribute">[SqlVersion]</see> implements (ADR-0137): binding the key with the version a
/// row was read at, and comparing a row's version with an expected one. Implemented explicitly by the generator.
/// </summary>
/// <typeparam name="TSelf">The record.</typeparam>
/// <typeparam name="TKey">The generated key type.</typeparam>
/// <typeparam name="TVersion">The type of the version property.</typeparam>
public interface ISqlVersionedRecord<TSelf, TKey, TVersion> : ISqlKeyedRecord<TSelf, TKey>
    where TSelf : ISqlVersionedRecord<TSelf, TKey, TVersion>
    where TKey : struct {
    /// <summary>Adds one typed parameter per key column and one for the version, named like the columns.</summary>
    static abstract void BindKeyAndVersion(DbCommand command, TSelf row);

    /// <summary>Whether <paramref name="row"/> is at <paramref name="version"/>.</summary>
    static abstract bool HasVersion(TSelf row, TVersion version);
}
