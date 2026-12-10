using System.ComponentModel;
using System.Data.Common;

namespace Elarion.Sql;

/// <summary>
/// A write of many whole rows of a record: on PostgreSQL one statement over one array parameter per column, elsewhere
/// the write of one row, sent once per row. The generator derives one per keyed record that has a column to write, for
/// the update of many rows by their keys (ADR-0175: <c>UPDATE … FROM unnest(…)</c>), and one per record under the
/// Npgsql provider for the insert of many rows (ADR-0179: <c>INSERT … SELECT * FROM unnest(…)</c>). Application code
/// calls <c>OverwriteManyAsync</c>, <c>UpdateManyAsync</c> or <c>InsertManyAsync</c>, never this type.
/// </summary>
/// <typeparam name="T">The record.</typeparam>
[EditorBrowsable(EditorBrowsableState.Never)]
public abstract class SqlManyRows<T> {
    /// <summary>Creates the writer from its texts.</summary>
    /// <param name="arrayCommandText">The one statement over arrays, for PostgreSQL; <see langword="null"/> when the
    /// record has an array column, which <c>unnest</c> cannot take apart.</param>
    /// <param name="rowCommandText">The write of one row: the update, parameters bound by <c>BindUpdateParameters</c>,
    /// or the insert, parameters bound by <c>BindInsertParameters</c>.</param>
    protected SqlManyRows(string? arrayCommandText, string rowCommandText) {
        ArgumentNullException.ThrowIfNull(rowCommandText);
        ArrayCommandText = arrayCommandText;
        RowCommandText = rowCommandText;
    }

    /// <summary>The one statement over arrays sent on PostgreSQL, or <see langword="null"/> when there is none.</summary>
    public string? ArrayCommandText { get; }

    /// <summary>The write of one row, sent once per row where <see cref="ArrayCommandText"/> is not used.</summary>
    public string RowCommandText { get; }

    /// <summary>Adds one array parameter per column <see cref="ArrayCommandText"/> takes, holding every row's value.</summary>
    public abstract void BindArrays(DbCommand command, ReadOnlySpan<T> rows);
}
