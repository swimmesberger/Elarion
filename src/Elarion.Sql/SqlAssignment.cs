using System.ComponentModel;
using System.Data.Common;

namespace Elarion.Sql;

/// <summary>
/// One column of a partial update by key and the value it gets (ADR-0137). Created by the generated
/// <c>Set</c> class of a keyed record — <c>Order.Set.Status(OrderStatus.Shipped)</c> — and passed to
/// <c>UpdateAsync</c>. An assignment carries a value, never an SQL expression: <c>count = count + 1</c> stays a
/// hand-written statement.
/// </summary>
/// <typeparam name="TRecord">The record whose column is assigned.</typeparam>
/// <remarks>
/// The column is identified by its position among the record's assignable columns, not by name, so the statement
/// text of a partial update is composed from the generator's column names only. A <see langword="default"/>
/// assignment names no column and is refused before any statement is sent.
/// </remarks>
public readonly struct SqlAssignment<TRecord> {
    // The assignable column's index plus one, so default(SqlAssignment<T>) names no column.
    private readonly int _column;

    /// <summary>Creates an assignment. Called by the generated <c>Set</c> class; application code uses that class.</summary>
    /// <param name="column">The index of the column among the record's assignable columns.</param>
    /// <param name="value">The value, already converted to what the provider binds (an enum's underlying value,
    /// a JSON document as text); <see langword="null"/> binds as <see cref="DBNull"/>.</param>
    /// <param name="configure">Sets a provider type on the parameter (<c>jsonb</c> under Npgsql), or
    /// <see langword="null"/>.</param>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public SqlAssignment(int column, object? value, Action<DbParameter>? configure = null) {
        ArgumentOutOfRangeException.ThrowIfNegative(column);
        _column = column + 1;
        Value = value;
        Configure = configure;
    }

    /// <summary>The index of the assigned column among the record's assignable columns, or -1 for a default value.</summary>
    public int Column => _column - 1;

    /// <summary>The value the column gets, as the provider binds it.</summary>
    public object? Value { get; }

    /// <summary>Sets a provider type on the parameter, or <see langword="null"/>.</summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public Action<DbParameter>? Configure { get; }
}
