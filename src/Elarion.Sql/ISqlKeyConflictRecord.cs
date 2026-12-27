using System.ComponentModel;

namespace Elarion.Sql;

/// <summary>
/// The contract of a keyed <see cref="SqlRecordAttribute">[SqlRecord]</see> whose key is not
/// <see cref="SqlGeneratedAttribute">[SqlGenerated]</see> (ADR-0250): its insert can meet a row with the same key, so it
/// has <see cref="SqlInsertFromExtensions.InsertMissingFromAsync{T}(ISqlStatementSession, SqlStatement, CancellationToken)"/>.
/// The generator implements it explicitly; a call for a record without it does not build.
/// </summary>
/// <typeparam name="TSelf">The record.</typeparam>
[EditorBrowsable(EditorBrowsableState.Never)]
public interface ISqlKeyConflictRecord<TSelf> : ISqlRecord<TSelf>
    where TSelf : ISqlKeyConflictRecord<TSelf> {
    /// <summary>The text after the query: <c>) AS src WHERE true ON CONFLICT (key) DO NOTHING</c>.</summary>
    static abstract string InsertMissingFromSuffix { get; }
}
