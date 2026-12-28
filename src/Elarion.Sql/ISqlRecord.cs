using System.Data.Common;

namespace Elarion.Sql;

/// <summary>
/// The self-mapping contract a <see cref="SqlRecordAttribute">[SqlRecord]</see> type implements
/// (ADR-0058): the generated partial exposes the row's mapper as a static member, so the query
/// extensions resolve it from the type argument alone — <c>connection.QueryAsync&lt;Order&gt;($"…")</c>,
/// no mapper instance threaded through the call. Resolution is a static field read (the cached
/// singleton), devirtualized under AOT; there is no reflection and no per-row dispatch change.
/// </summary>
/// <remarks>
/// C# cannot locate a separate <c>OrderSqlMapper</c> class from <c>Order</c> alone (no associated
/// types), so the mapper is advertised through this static-abstract member on the row type itself.
/// The generator implements it on a generated partial, so your declaration is untouched; the row type
/// must be declared <c>partial</c> (else <c>ELSQL010</c>). The generated partial also exposes
/// <c>Table</c> and <c>Select</c> fragments for composing hand-written SQL without <c>:raw</c>.
/// </remarks>
public interface ISqlRecord<TSelf> where TSelf : ISqlRecord<TSelf> {
    /// <summary>The row's generated mapper (a cached singleton).</summary>
    static abstract ISqlRowMapper<TSelf> SqlMapper { get; }

    /// <summary>The table's name as a trusted SQL fragment: the generated <c>Order.Table</c>, for code generic in the record.</summary>
    static abstract SqlStatement Table { get; }

    /// <summary>
    /// The <c>SELECT</c>-list prefix over the mapped columns as a trusted SQL fragment: the generated <c>Order.Select</c>, for
    /// code generic in the record.
    /// </summary>
    static abstract SqlStatement Select { get; }

    /// <summary>
    /// The mapped columns in declaration order, for a statement composed over a record known only as a type argument
    /// (ADR-0288). A new list per call: read it once, when the statement is composed.
    /// </summary>
    [System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
    static abstract IReadOnlyList<SqlMappedColumn> MappedColumns { get; }

    /// <summary>
    /// The full-row <c>INSERT</c> command text over every column that is not
    /// <see cref="SqlGeneratedAttribute">[SqlGenerated]</see>, parameters matching
    /// <see cref="BindInsertParameters"/> — backs the insert helpers. For a projection row with no physical
    /// table this points at a non-existent table and inserting fails loud.
    /// </summary>
    static abstract string InsertCommandText { get; }

    /// <summary>
    /// <see cref="InsertCommandText"/> followed by <c>RETURNING</c> every column, or <see langword="null"/> when
    /// the record has no <see cref="SqlGeneratedAttribute">[SqlGenerated]</see> column: then the row that was
    /// inserted is the row as stored, and the insert reads nothing back.
    /// </summary>
    static abstract string? InsertReturningCommandText { get; }

    /// <summary>
    /// Adds one typed parameter per column that is not <see cref="SqlGeneratedAttribute">[SqlGenerated]</see>,
    /// named like the column, so a value the database assigns is never sent.
    /// </summary>
    static abstract void BindInsertParameters(DbCommand command, TSelf row);

    /// <summary>
    /// The record's binary COPY writer (ADR-0174), generated under the Npgsql provider; <see langword="null"/> when the
    /// record has none, and <c>CopyInAsync</c> then inserts the rows one command each.
    /// </summary>
    static virtual SqlCopyIn<TSelf>? CopyIn => null;

    /// <summary>
    /// The record's insert of many rows as one statement over one array per column (ADR-0179), generated under the
    /// Npgsql provider for a record without an array column; <see langword="null"/> when the record has none, and
    /// <c>InsertManyAsync</c> then sends a batch of inserts, one per row.
    /// </summary>
    static virtual SqlManyRows<TSelf>? InsertMany => null;

    /// <summary>
    /// The record's tenant column when it is <see cref="SqlTenantScopedAttribute">[SqlTenantScoped]</see> (ADR-0190), else
    /// <see langword="null"/>: every statement of the tier scopes such a record to the session's current tenant.
    /// </summary>
    [System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
    static virtual SqlTenantColumn? Tenant => null;

    /// <summary>
    /// The texts of the record's insert from a query (ADR-0250), generated for every
    /// <see cref="SqlRecordAttribute">[SqlRecord]</see>; read by <see cref="SqlInsertFromExtensions"/>.
    /// </summary>
    [System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
    static virtual SqlInsertFromTexts InsertFromTexts => throw new NotSupportedException(
        $"{typeof(TSelf)} has no insert from a query: it is no [SqlRecord], or its generated code is older than this version " +
        "of Elarion.Sql; rebuild the project that declares it.");
}
