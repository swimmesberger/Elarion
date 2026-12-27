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
    private const string TenantPlaceholder = "@" + SqlTenantColumn.ParameterName;

    /// <summary>
    /// The text after the query. The line break ends a comment on the query's last line, and <c>WHERE true</c> is what
    /// SQLite's parser needs between a <c>SELECT</c> and <c>ON CONFLICT</c>; PostgreSQL ignores it.
    /// </summary>
    public const string Suffix = "\n) AS src WHERE true";

    private readonly string _beforeTenant;
    private readonly string? _afterTenant;

    /// <summary>Creates the texts; called by the generated mapper.</summary>
    /// <param name="prefix">The text before the query, <c>INSERT INTO t (a, b) SELECT src.a, src.b FROM (</c> and a line
    /// break; the tenant column of a tenant-scoped record is selected as <c>@elarion_tenant</c>.</param>
    /// <param name="returning">The clause that reads the inserted rows back, in the mapper's column order.</param>
    public SqlInsertFromTexts(string prefix, string returning) {
        ArgumentException.ThrowIfNullOrEmpty(prefix);
        ArgumentException.ThrowIfNullOrEmpty(returning);
        Prefix = prefix;
        Returning = returning;
        var at = prefix.IndexOf(TenantPlaceholder, StringComparison.Ordinal);
        _beforeTenant = at < 0 ? prefix : prefix[..at];
        _afterTenant = at < 0 ? null : prefix[(at + TenantPlaceholder.Length)..];
    }

    /// <summary>The text before the query.</summary>
    public string Prefix { get; }

    /// <summary>The <c>RETURNING</c> clause of every column, after <see cref="Suffix"/>.</summary>
    public string Returning { get; }

    /// <summary>The whole statement: <paramref name="query"/> between the texts, <paramref name="tenant"/> bound as a value.</summary>
    internal SqlStatement Compose(SqlStatement query, object? tenant, string suffix) {
        if (_afterTenant is null) return SqlStatement.Verbatim(Prefix) + query + SqlStatement.Verbatim(suffix);

        var prefix = new SqlStatement(
            [SqlSegment.OfLiteral(_beforeTenant), SqlSegment.OfValue(tenant), SqlSegment.OfLiteral(_afterTenant)],
            Prefix.Length, 1);
        return prefix + query + SqlStatement.Verbatim(suffix);
    }
}
