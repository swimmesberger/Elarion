using Elarion.Sql;

namespace Elarion.Tests.SqlMapping;

/// <summary>The declared queries of spec 0043 over the key statement records, as a handler would keep them.</summary>
public static partial class KeyOrderQueries {
    [SqlQuery("""
        SELECT id, customer, status, shipped_at, version
        FROM key_orders
        WHERE customer = @customer AND status = @status
        ORDER BY id
        """)]
    public static partial Task<List<KeyOrder>> OfCustomerAsync(
        ISqlStatementSession db, string customer, KeyOrderStatus status, CancellationToken ct);

    [SqlQuery("SELECT id, customer, status, shipped_at, version FROM key_orders WHERE id = @id")]
    public static partial ValueTask<KeyOrder?> FindAsync(ISqlStatementSession db, Guid id, CancellationToken ct);

    [SqlQuery("SELECT id, customer, status, shipped_at, version FROM key_orders WHERE customer = @customer")]
    public static partial Task<KeyOrder?> OnlyOfCustomerAsync(ISqlStatementSession db, string customer, CancellationToken ct);

    // The same name twice, and a nullable value: bound once, the null typed.
    [SqlQuery("""
        UPDATE key_orders SET shipped_at = @shippedAt, status = @status
        WHERE customer = @customer AND (customer <> '@notAPlaceholder' OR customer = @customer)
        """)]
    public static partial Task<int> ShipAsync(
        ISqlStatementSession db, string customer, KeyOrderStatus status, DateTimeOffset? shippedAt, CancellationToken ct);
}

/// <summary>
/// Declared queries with optional filters (spec 0044), each declared twice: folded into query variants, and as one text
/// (<c>FoldOptionalFilters = false</c>), so a test compares the rows of every variant with the rows of the SQL as written.
/// </summary>
public static partial class KeyOrderSearches {
    private const string Columns = "SELECT id, customer, status, shipped_at, version FROM key_orders";

    // Two flat filters.
    private const string Flat = Columns + """

        WHERE (@customer IS NULL OR customer = @customer) AND (@status IS NULL OR status = @status)
        ORDER BY id
        """;

    // A filter inside another's condition, whose condition holds an OR and a test of a null column.
    private const string Nested = Columns + """

        WHERE (@customer IS NULL OR (customer = @customer AND (@shippedAfter IS NULL OR shipped_at >= @shippedAfter OR shipped_at IS NULL)))
        ORDER BY id
        """;

    // A subquery, a CASE, NOT, and a parameter named both in a filter and outside it.
    private const string Shapes = Columns + """

        WHERE id IN (SELECT id FROM key_orders WHERE (@status IS NULL OR status = @status))
          AND CASE WHEN (@customer IS NULL OR customer <> @customer) THEN TRUE ELSE customer = @customer END
          AND NOT (@prefix IS NULL OR customer LIKE @prefix)
        ORDER BY id
        """;

    // A common table expression.
    private const string Cte = """
        WITH scoped AS (SELECT id FROM key_orders WHERE (@customer IS NULL OR customer = @customer))
        SELECT id, customer, status, shipped_at, version FROM key_orders
        WHERE id IN (SELECT id FROM scoped) AND (@status IS NULL OR status = @status)
        ORDER BY id
        """;

    [SqlQuery(Flat)]
    public static partial Task<List<KeyOrder>> FlatAsync(ISqlStatementSession db, string? customer, KeyOrderStatus? status, CancellationToken ct);

    [SqlQuery(Flat, FoldOptionalFilters = false)]
    public static partial Task<List<KeyOrder>> FlatAsWrittenAsync(ISqlStatementSession db, string? customer, KeyOrderStatus? status, CancellationToken ct);

    [SqlQuery(Nested)]
    public static partial Task<List<KeyOrder>> NestedAsync(ISqlStatementSession db, string? customer, DateTimeOffset? shippedAfter, CancellationToken ct);

    [SqlQuery(Nested, FoldOptionalFilters = false)]
    public static partial Task<List<KeyOrder>> NestedAsWrittenAsync(ISqlStatementSession db, string? customer, DateTimeOffset? shippedAfter, CancellationToken ct);

    [SqlQuery(Shapes)]
    public static partial Task<List<KeyOrder>> ShapesAsync(ISqlStatementSession db, string? customer, KeyOrderStatus? status, string? prefix, CancellationToken ct);

    [SqlQuery(Shapes, FoldOptionalFilters = false)]
    public static partial Task<List<KeyOrder>> ShapesAsWrittenAsync(ISqlStatementSession db, string? customer, KeyOrderStatus? status, string? prefix, CancellationToken ct);

    [SqlQuery(Cte)]
    public static partial Task<List<KeyOrder>> CteAsync(ISqlStatementSession db, string? customer, KeyOrderStatus? status, CancellationToken ct);

    [SqlQuery(Cte, FoldOptionalFilters = false)]
    public static partial Task<List<KeyOrder>> CteAsWrittenAsync(ISqlStatementSession db, string? customer, KeyOrderStatus? status, CancellationToken ct);
}
