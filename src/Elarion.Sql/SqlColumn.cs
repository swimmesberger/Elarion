namespace Elarion.Sql;

/// <summary>
/// A column of the SQL record <typeparamref name="TRecord"/>: a column token (ADR-0159). The generator writes one per
/// mapped column on the record, <c>Order.SqlColumns.CreatedAt</c>, so that a column name reaches SQL text only from
/// the record's own mapping, never from a string. <see cref="SqlOrderBy"/> accepts nothing else, and an interpolated
/// statement splices a token as the column's name (<c>{Order.SqlColumns.CreatedAt}</c>) where a string would bind as a
/// parameter.
/// </summary>
/// <remarks>
/// The constructor is for generated code. Text given to it is spliced into statements exactly, as
/// <see cref="SqlStatement.Verbatim"/> splices it, so the analyzer <c>ELSQL042</c> reports a call whose text is not a
/// compile-time constant.
/// </remarks>
/// <typeparam name="TRecord">The record whose column this is.</typeparam>
/// <example>
/// <code>
/// var orderBy = request.Sort switch {
///     "name" => SqlOrderBy.Ascending(Customer.SqlColumns.Name),
///     _ => SqlOrderBy.Descending(Customer.SqlColumns.CreatedAt)
/// };
/// var rows = await db.QueryAsync&lt;Customer&gt;($"{Customer.Select} {orderBy} LIMIT {limit}", ct);
/// </code>
/// </example>
public sealed class SqlColumn<TRecord> : ISqlColumnText {
    /// <summary>Creates the token of the column <paramref name="name"/> of the table <paramref name="table"/>.</summary>
    /// <param name="table">The record's table, as its statements name it.</param>
    /// <param name="name">The column, as the record's statements name it: quoted where its name needs it (ADR-0185).</param>
    public SqlColumn(string table, string name) {
        ArgumentException.ThrowIfNullOrWhiteSpace(table);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        Table = table;
        Name = name;
        Text = name;
    }

    private SqlColumn(string table, string name, string text) {
        Table = table;
        Name = name;
        Text = text;
    }

    /// <summary>The record's table, as its statements name it.</summary>
    public string Table { get; }

    /// <summary>The column's name as SQL text: <c>created_at</c>, or <c>"CreatedAt"</c> for a name that needs quotes.</summary>
    public string Name { get; }

    /// <summary>
    /// The same column named with its table, <c>orders.created_at</c>: for a statement that joins tables with a column
    /// of the same name.
    /// </summary>
    public SqlColumn<TRecord> Qualified => new(Table, Name, Table + "." + Name);

    /// <summary>The same column named with <paramref name="alias"/>, or with its table for <see langword="null"/>.</summary>
    internal SqlColumn<TRecord> In(string? alias) {
        return alias is null ? Qualified : new SqlColumn<TRecord>(Table, Name, alias + "." + Name);
    }

    /// <summary>The text the token splices: the column's name, or <c>table.column</c> for <see cref="Qualified"/>.</summary>
    public string Text { get; }

    /// <inheritdoc />
    public override string ToString() {
        return Text;
    }
}

/// <summary>A column token's text, for the interpolation handler, which sees a token whose record it does not know.</summary>
internal interface ISqlColumnText {
    string Text { get; }
}
