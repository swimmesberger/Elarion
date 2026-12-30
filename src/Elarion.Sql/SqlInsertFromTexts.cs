using System.ComponentModel;

namespace Elarion.Sql;

/// <summary>
/// The texts of a record's insert from a query (ADR-0250), around the caller's query: the insert's column list with the
/// select list that takes each column from the query's output column of the same name, and the <c>RETURNING</c> of every
/// column. The conflict clauses are in <see cref="ISqlKeyConflictRecord{TSelf}"/> and
/// <see cref="ISqlUpsertableRecord{TSelf}"/>. Generated per record; application code calls
/// <see cref="SqlInsertFromExtensions"/>.
/// </summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public sealed class SqlInsertFromTexts {
    /// <summary>
    /// The text after the query. The line break ends a comment on the query's last line, and <c>WHERE true</c> is what
    /// SQLite's parser needs between a <c>SELECT</c> and <c>ON CONFLICT</c>; PostgreSQL ignores it.
    /// </summary>
    public const string Suffix = "\n) AS src WHERE true";

    /// <summary>Creates the texts; called by the generated mapper.</summary>
    /// <param name="prefix">The text before the query, <c>INSERT INTO t (a, b) SELECT src.a, src.b FROM (</c> and a line
    /// break.</param>
    /// <param name="returning">The clause that reads the inserted rows back, in the mapper's column order.</param>
    public SqlInsertFromTexts(string prefix, string returning) {
        ArgumentException.ThrowIfNullOrEmpty(prefix);
        ArgumentException.ThrowIfNullOrEmpty(returning);
        Prefix = prefix;
        Returning = returning;
    }

    /// <summary>The text before the query.</summary>
    public string Prefix { get; }

    /// <summary>The <c>RETURNING</c> clause of every column, after <see cref="Suffix"/>.</summary>
    public string Returning { get; }

    /// <summary>The whole statement: <paramref name="query"/> between the texts.</summary>
    internal SqlStatement Compose(SqlStatement query, string suffix) {
        return SqlStatement.Verbatim(Prefix) + query + SqlStatement.Verbatim(suffix);
    }
}
