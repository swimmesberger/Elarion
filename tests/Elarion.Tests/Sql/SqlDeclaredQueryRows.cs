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
    public static partial SqlQuery<List<KeyOrder>> OfCustomer(string customer, KeyOrderStatus status);

    [SqlQuery("SELECT id, customer, status, shipped_at, version FROM key_orders WHERE id = @id")]
    public static partial SqlQuery<KeyOrder?> Find(Guid id);

    [SqlQuery("SELECT id, customer, status, shipped_at, version FROM key_orders WHERE customer = @customer")]
    public static partial SqlQuery<KeyOrder?> OnlyOfCustomer(string customer);

    // The same name twice, and a nullable value: bound once, the null typed.
    [SqlQuery("""
        UPDATE key_orders SET shipped_at = @shippedAt, status = @status
        WHERE customer = @customer AND (customer <> '@notAPlaceholder' OR customer = @customer)
        """)]
    public static partial SqlQuery<int> Ship(string customer, KeyOrderStatus status, DateTimeOffset? shippedAt);
}

/// <summary>
/// Declared queries with optional filters (spec 0044), each declared twice: folded into query variants, and as one text
/// (<c>FoldOptionalFilters = false</c>), so a test compares the rows of every variant with the rows of the SQL as written.
/// </summary>
public static partial class KeyOrderSearches {
    private const string Columns = "SELECT id, customer, status, shipped_at, version FROM key_orders";

    // Two flat filters.
    private const string FlatSql = Columns + """

        WHERE (@customer IS NULL OR customer = @customer) AND (@status IS NULL OR status = @status)
        ORDER BY id
        """;

    // A filter inside another's condition, whose condition holds an OR and a test of a null column.
    private const string NestedSql = Columns + """

        WHERE (@customer IS NULL OR (customer = @customer AND (@shippedAfter IS NULL OR shipped_at >= @shippedAfter OR shipped_at IS NULL)))
        ORDER BY id
        """;

    // A subquery, a CASE, NOT, and a parameter named both in a filter and outside it.
    private const string ShapesSql = Columns + """

        WHERE id IN (SELECT id FROM key_orders WHERE (@status IS NULL OR status = @status))
          AND CASE WHEN (@customer IS NULL OR customer <> @customer) THEN TRUE ELSE customer = @customer END
          AND NOT (@prefix IS NULL OR customer LIKE @prefix)
        ORDER BY id
        """;

    // A common table expression.
    private const string CteSql = """
        WITH scoped AS (SELECT id FROM key_orders WHERE (@customer IS NULL OR customer = @customer))
        SELECT id, customer, status, shipped_at, version FROM key_orders
        WHERE id IN (SELECT id FROM scoped) AND (@status IS NULL OR status = @status)
        ORDER BY id
        """;

    [SqlQuery(FlatSql)]
    public static partial SqlQuery<List<KeyOrder>> Flat(string? customer, KeyOrderStatus? status);

    [SqlQuery(FlatSql, FoldOptionalFilters = false)]
    public static partial SqlQuery<List<KeyOrder>> FlatAsWritten(string? customer, KeyOrderStatus? status);

    [SqlQuery(NestedSql)]
    public static partial SqlQuery<List<KeyOrder>> Nested(string? customer, DateTimeOffset? shippedAfter);

    [SqlQuery(NestedSql, FoldOptionalFilters = false)]
    public static partial SqlQuery<List<KeyOrder>> NestedAsWritten(string? customer, DateTimeOffset? shippedAfter);

    [SqlQuery(ShapesSql)]
    public static partial SqlQuery<List<KeyOrder>> Shapes(string? customer, KeyOrderStatus? status, string? prefix);

    [SqlQuery(ShapesSql, FoldOptionalFilters = false)]
    public static partial SqlQuery<List<KeyOrder>> ShapesAsWritten(
        string? customer, KeyOrderStatus? status, string? prefix);

    [SqlQuery(CteSql)]
    public static partial SqlQuery<List<KeyOrder>> Cte(string? customer, KeyOrderStatus? status);

    [SqlQuery(CteSql, FoldOptionalFilters = false)]
    public static partial SqlQuery<List<KeyOrder>> CteAsWritten(string? customer, KeyOrderStatus? status);
}
