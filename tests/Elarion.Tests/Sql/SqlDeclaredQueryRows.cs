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
