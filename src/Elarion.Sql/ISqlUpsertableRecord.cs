using System.ComponentModel;

namespace Elarion.Sql;

/// <summary>
/// The contract of a <see cref="SqlRecordAttribute">[SqlRecord]</see> that has <c>UpsertAsync</c> (ADR-0250): keyed, its
/// key not <see cref="SqlGeneratedAttribute">[SqlGenerated]</see>, without a
/// <see cref="SqlVersionAttribute">[SqlVersion]</see>. It has
/// <see cref="SqlInsertFromExtensions.UpsertFromAsync{T}(ISqlStatementSession, SqlStatement, CancellationToken)"/> too.
/// The generator implements it explicitly; a call for a record without it does not build.
/// </summary>
/// <typeparam name="TSelf">The record.</typeparam>
[EditorBrowsable(EditorBrowsableState.Never)]
public interface ISqlUpsertableRecord<TSelf> : ISqlRecord<TSelf>
    where TSelf : ISqlUpsertableRecord<TSelf> {
    /// <summary>
    /// The text after the query: <c>) AS src WHERE true ON CONFLICT (key) DO UPDATE SET …</c> with the assignments of
    /// <c>UpsertAsync</c>.
    /// </summary>
    static abstract string UpsertFromSuffix { get; }
}
