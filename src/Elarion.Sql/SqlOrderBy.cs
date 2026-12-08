using System.Text;

namespace Elarion.Sql;

/// <summary>
/// The <c>ORDER BY</c> of a hand-written statement, made of column tokens only (ADR-0159): a sort column taken from a
/// request is mapped to a <see cref="SqlColumn{TRecord}"/> by the handler, and never spliced as text. It is immutable,
/// so a default order can be a static field, and it splices into an interpolated statement as
/// <c>ORDER BY a ASC, b DESC NULLS LAST</c>, next to a <see cref="SqlWhere"/> and the values bound as parameters.
/// </summary>
/// <remarks>
/// <para>
/// The handler names the columns a client may sort by, in a <c>switch</c> over the request's value: sorting by every
/// column of a table is rarely meant (an unindexed column, a column whose order leaks what it holds). An order that
/// ends in a unique column (<c>ThenAscending(Order.SqlColumns.Id)</c>) is stable, which a page of a list needs.
/// </para>
/// <para>
/// A nullable column sorts its <c>NULL</c>s where the database puts them unless the order says otherwise: PostgreSQL
/// last when ascending and first when descending, SQLite the opposite. Pass <see cref="SqlNullOrder.First"/> or
/// <see cref="SqlNullOrder.Last"/> for the same order on both (ADR-0168); SQLite reads <c>NULLS FIRST</c> and
/// <c>NULLS LAST</c> since 3.30, older than the SQLite <c>Microsoft.Data.Sqlite</c> bundles.
/// </para>
/// <para>
/// <see cref="Reversed"/> gives the exact reverse of an order, and <see cref="Terms"/> the columns, directions and null
/// orders, for code that builds on an order.
/// </para>
/// </remarks>
/// <example>
/// <code>
/// var orderBy = query.Sort switch {
///     "name" => SqlOrderBy.Ascending(Device.SqlColumns.Name),
///     "-name" => SqlOrderBy.Descending(Device.SqlColumns.Name),
///     "lastSeen" => SqlOrderBy.Descending(Device.SqlColumns.LastSeenAt, SqlNullOrder.Last),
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

    /// <summary>The columns in the order they sort by, each with its direction and null order; never empty.</summary>
    public IReadOnlyList<SqlOrderTerm> Terms => _terms;

    /// <summary>Sorts by <paramref name="column"/>, smallest first.</summary>
    /// <param name="column">The column token, <c>Order.SqlColumns.CreatedAt</c>.</param>
    /// <param name="nulls">Where the column's <c>NULL</c>s go; the database's default unless set.</param>
    public static SqlOrderBy Ascending<TRecord>(SqlColumn<TRecord> column, SqlNullOrder nulls = SqlNullOrder.Default) {
        return By(column, descending: false, nulls);
    }

    /// <summary>Sorts by <paramref name="column"/>, largest first.</summary>
    /// <param name="column">The column token, <c>Order.SqlColumns.CreatedAt</c>.</param>
    /// <param name="nulls">Where the column's <c>NULL</c>s go; the database's default unless set.</param>
    public static SqlOrderBy Descending<TRecord>(SqlColumn<TRecord> column, SqlNullOrder nulls = SqlNullOrder.Default) {
        return By(column, descending: true, nulls);
    }

    /// <summary>Sorts by <paramref name="column"/> in the direction a request asked for.</summary>
    /// <param name="column">The column token, <c>Order.SqlColumns.CreatedAt</c>.</param>
    /// <param name="descending">Whether the largest value comes first.</param>
    /// <param name="nulls">Where the column's <c>NULL</c>s go; the database's default unless set.</param>
    public static SqlOrderBy By<TRecord>(SqlColumn<TRecord> column, bool descending,
        SqlNullOrder nulls = SqlNullOrder.Default) {
        ArgumentNullException.ThrowIfNull(column);
        return new SqlOrderBy([Term(column, descending, nulls)]);
    }

    /// <summary>This order, then <paramref name="column"/> smallest first among rows this order ties.</summary>
    /// <param name="column">The column token.</param>
    /// <param name="nulls">Where the column's <c>NULL</c>s go; the database's default unless set.</param>
    public SqlOrderBy ThenAscending<TRecord>(SqlColumn<TRecord> column, SqlNullOrder nulls = SqlNullOrder.Default) {
        return ThenBy(column, descending: false, nulls);
    }

    /// <summary>This order, then <paramref name="column"/> largest first among rows this order ties.</summary>
    /// <param name="column">The column token.</param>
    /// <param name="nulls">Where the column's <c>NULL</c>s go; the database's default unless set.</param>
    public SqlOrderBy ThenDescending<TRecord>(SqlColumn<TRecord> column, SqlNullOrder nulls = SqlNullOrder.Default) {
        return ThenBy(column, descending: true, nulls);
    }

    /// <summary>This order, then <paramref name="column"/> in the direction a request asked for.</summary>
    /// <param name="column">The column token.</param>
    /// <param name="descending">Whether the largest value comes first.</param>
    /// <param name="nulls">Where the column's <c>NULL</c>s go; the database's default unless set.</param>
    public SqlOrderBy ThenBy<TRecord>(SqlColumn<TRecord> column, bool descending,
        SqlNullOrder nulls = SqlNullOrder.Default) {
        ArgumentNullException.ThrowIfNull(column);
        return new SqlOrderBy([.. _terms, Term(column, descending, nulls)]);
    }

    /// <summary>
    /// The exact reverse of this order: every direction flipped, and every explicit null order with it, so the rows come
    /// back last first. A term that leaves its <c>NULL</c>s to the database stays so, because PostgreSQL and SQLite both
    /// move them to the other end when the direction flips.
    /// </summary>
    /// <example>
    /// <code>
    /// // The rows before a boundary, nearest first; reverse the page afterwards to show it in the list's order.
    /// var backwards = Newest.Reversed();
    /// </code>
    /// </example>
    public SqlOrderBy Reversed() {
        var reversed = new SqlOrderTerm[_terms.Length];
        for (var i = 0; i < _terms.Length; i++) reversed[i] = _terms[i].Reversed();

        return new SqlOrderBy(reversed);
    }

    /// <summary>
    /// The order as a statement fragment, <c>ORDER BY a ASC, b DESC NULLS LAST</c>. Splicing a <see cref="SqlOrderBy"/>
    /// into an interpolation calls this for you.
    /// </summary>
    public SqlStatement ToSql() {
        var builder = new StringBuilder("ORDER BY ", 9 + 16 * _terms.Length);
        for (var i = 0; i < _terms.Length; i++) {
            if (i > 0) builder.Append(", ");
            AppendTerm(builder, _terms[i].Column, _terms[i].Descending, _terms[i].Nulls);
        }

        return SqlStatement.Verbatim(builder.ToString());
    }

    /// <summary>The fragment's text, <c>ORDER BY a ASC, b DESC</c>.</summary>
    public override string ToString() {
        return ToSql().Text;
    }

    /// <summary>One term as the tier renders it, here and in a page the session orders: <c>a DESC NULLS LAST</c>.</summary>
    internal static void AppendTerm(StringBuilder builder, string column, bool descending, SqlNullOrder nulls) {
        builder.Append(column).Append(descending ? " DESC" : " ASC");
        if (nulls == SqlNullOrder.First) builder.Append(" NULLS FIRST");
        else if (nulls == SqlNullOrder.Last) builder.Append(" NULLS LAST");
    }

    private static SqlOrderTerm Term<TRecord>(SqlColumn<TRecord> column, bool descending, SqlNullOrder nulls) {
        if (!Enum.IsDefined(nulls)) throw new ArgumentOutOfRangeException(nameof(nulls), nulls, null);

        return new SqlOrderTerm(column.Text, descending, nulls);
    }
}

/// <summary>One column of a <see cref="SqlOrderBy"/>, its direction and where its <c>NULL</c>s go.</summary>
/// <param name="Column">The column's text, as its token splices it: <c>created_at</c>, or <c>orders.created_at</c>.</param>
/// <param name="Descending">Whether the largest value comes first.</param>
/// <param name="Nulls">Where the column's <c>NULL</c>s go; <see cref="SqlNullOrder.Default"/> leaves it to the database.</param>
public readonly record struct SqlOrderTerm(string Column, bool Descending, SqlNullOrder Nulls = SqlNullOrder.Default) {
    /// <summary>The term in the other direction, with an explicit null order moved to the other end.</summary>
    public SqlOrderTerm Reversed() {
        return new SqlOrderTerm(Column, !Descending, Nulls switch {
            SqlNullOrder.First => SqlNullOrder.Last,
            SqlNullOrder.Last => SqlNullOrder.First,
            _ => SqlNullOrder.Default
        });
    }
}

/// <summary>Where a <see cref="SqlOrderBy"/> term puts the column's <c>NULL</c>s (ADR-0168).</summary>
public enum SqlNullOrder {
    /// <summary>
    /// Where the database puts them, rendered without a <c>NULLS</c> clause: PostgreSQL treats <c>NULL</c> as larger
    /// than every value (last ascending, first descending), SQLite as smaller (first ascending, last descending).
    /// </summary>
    Default = 0,

    /// <summary><c>NULLS FIRST</c>: before every value, in either direction, on every database.</summary>
    First = 1,

    /// <summary><c>NULLS LAST</c>: after every value, in either direction, on every database.</summary>
    Last = 2
}
