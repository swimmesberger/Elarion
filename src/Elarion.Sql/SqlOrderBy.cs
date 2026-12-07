using System.Text;

namespace Elarion.Sql;

/// <summary>
/// The <c>ORDER BY</c> of a hand-written statement, made of column tokens only (ADR-0159): a sort column taken from a
/// request is mapped to a <see cref="SqlColumn{TRecord}"/> by the handler, and never spliced as text. It is immutable,
/// so a default order can be a static field, and it splices into an interpolated statement as
/// <c>ORDER BY a ASC, b DESC</c>, next to a <see cref="SqlWhere"/> and the values bound as parameters.
/// </summary>
/// <remarks>
/// <para>
/// The handler names the columns a client may sort by, in a <c>switch</c> over the request's value: sorting by every
/// column of a table is rarely meant (an unindexed column, a column whose order leaks what it holds). An order that
/// ends in a unique column (<c>ThenAscending(Order.SqlColumns.Id)</c>) is stable, which a page of a list needs.
/// </para>
/// <para>
/// <see cref="Terms"/> gives the columns and directions in order, for code that builds on an order, such as a page
/// read by the last row's sort values.
/// </para>
/// </remarks>
/// <example>
/// <code>
/// var orderBy = query.Sort switch {
///     "name" => SqlOrderBy.Ascending(Device.SqlColumns.Name),
///     "-name" => SqlOrderBy.Descending(Device.SqlColumns.Name),
///     _ => SqlOrderBy.Descending(Device.SqlColumns.RegisteredAt)
/// };
/// var where = new SqlWhere();
/// if (query.Kind is { } kind) where.And($"kind = {kind}");
/// var rows = await db.QueryAsync&lt;Device&gt;(
///     $"{Device.Select} {where} {orderBy.ThenAscending(Device.SqlColumns.DeviceId)} LIMIT {query.Limit}", ct);
/// </code>
/// </example>
public sealed class SqlOrderBy {
    private readonly SqlOrderTerm[] _terms;

    private SqlOrderBy(SqlOrderTerm[] terms) {
        _terms = terms;
    }

    /// <summary>The columns in the order they sort by, each with its direction; never empty.</summary>
    public IReadOnlyList<SqlOrderTerm> Terms => _terms;

    /// <summary>Sorts by <paramref name="column"/>, smallest first.</summary>
    /// <param name="column">The column token, <c>Order.SqlColumns.CreatedAt</c>.</param>
    public static SqlOrderBy Ascending<TRecord>(SqlColumn<TRecord> column) {
        return By(column, descending: false);
    }

    /// <summary>Sorts by <paramref name="column"/>, largest first.</summary>
    /// <param name="column">The column token, <c>Order.SqlColumns.CreatedAt</c>.</param>
    public static SqlOrderBy Descending<TRecord>(SqlColumn<TRecord> column) {
        return By(column, descending: true);
    }

    /// <summary>Sorts by <paramref name="column"/> in the direction a request asked for.</summary>
    /// <param name="column">The column token, <c>Order.SqlColumns.CreatedAt</c>.</param>
    /// <param name="descending">Whether the largest value comes first.</param>
    public static SqlOrderBy By<TRecord>(SqlColumn<TRecord> column, bool descending) {
        ArgumentNullException.ThrowIfNull(column);
        return new SqlOrderBy([new SqlOrderTerm(column.Text, descending)]);
    }

    /// <summary>This order, then <paramref name="column"/> smallest first among rows this order ties.</summary>
    /// <param name="column">The column token.</param>
    public SqlOrderBy ThenAscending<TRecord>(SqlColumn<TRecord> column) {
        return ThenBy(column, descending: false);
    }

    /// <summary>This order, then <paramref name="column"/> largest first among rows this order ties.</summary>
    /// <param name="column">The column token.</param>
    public SqlOrderBy ThenDescending<TRecord>(SqlColumn<TRecord> column) {
        return ThenBy(column, descending: true);
    }

    /// <summary>This order, then <paramref name="column"/> in the direction a request asked for.</summary>
    /// <param name="column">The column token.</param>
    /// <param name="descending">Whether the largest value comes first.</param>
    public SqlOrderBy ThenBy<TRecord>(SqlColumn<TRecord> column, bool descending) {
        ArgumentNullException.ThrowIfNull(column);
        return new SqlOrderBy([.. _terms, new SqlOrderTerm(column.Text, descending)]);
    }

    /// <summary>
    /// The order as a statement fragment, <c>ORDER BY a ASC, b DESC</c>. Splicing a <see cref="SqlOrderBy"/> into an
    /// interpolation calls this for you.
    /// </summary>
    public SqlStatement ToSql() {
        var builder = new StringBuilder("ORDER BY ", 9 + 16 * _terms.Length);
        for (var i = 0; i < _terms.Length; i++) {
            if (i > 0) builder.Append(", ");
            builder.Append(_terms[i].Column).Append(_terms[i].Descending ? " DESC" : " ASC");
        }

        return SqlStatement.Verbatim(builder.ToString());
    }

    /// <summary>The fragment's text, <c>ORDER BY a ASC, b DESC</c>.</summary>
    public override string ToString() {
        return ToSql().Text;
    }
}

/// <summary>One column of a <see cref="SqlOrderBy"/> and its direction.</summary>
/// <param name="Column">The column's text, as its token splices it: <c>created_at</c>, or <c>orders.created_at</c>.</param>
/// <param name="Descending">Whether the largest value comes first.</param>
public readonly record struct SqlOrderTerm(string Column, bool Descending);
