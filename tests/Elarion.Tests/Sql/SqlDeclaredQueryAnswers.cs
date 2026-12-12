using Elarion.Sql;

namespace Elarion.Tests.SqlMapping;

/// <summary>A response of a handler, read from rows without a SQL record (spec 0047): a positional record.</summary>
public sealed record KeyOrderSummary(Guid Id, string Customer, KeyOrderStatus Status, DateTimeOffset? ShippedAt);

/// <summary>A plain row type read through its initializer, one member of it from a column named after it in snake_case.</summary>
public sealed class KeyOrderOrderer {
    public required Guid Id { get; init; }

    public string? OrderedBy { get; set; }
}

/// <summary>A plain row type that is a positional record struct, answered as <c>T?</c>.</summary>
public readonly record struct KeyOrderCount(string Customer, long Orders);

/// <summary>
/// The declared queries of spec 0047: what each answers follows what its statement returns, a single value, a plain row
/// type, the rows changed or nothing. The SQL is portable, so SQLite and PostgreSQL answer alike.
/// </summary>
public static partial class KeyOrderAnswers {
    // The sum of an int is bigint on PostgreSQL: the cast keeps the int the method answers (SC-001).
    [SqlQuery("SELECT CAST(coalesce(sum(length(customer)), 0) AS integer) FROM key_orders WHERE customer = @customer")]
    public static partial Task<int> LettersOfAsync(ISqlStatementSession db, string customer, CancellationToken ct);

    [SqlQuery("SELECT count(*) FROM key_orders WHERE customer = @customer")]
    public static partial ValueTask<long> CountOfAsync(ISqlStatementSession db, string customer, CancellationToken ct);

    [SqlQuery("SELECT CAST(max(version) AS bigint) FROM key_orders WHERE customer = @customer")]
    public static partial Task<long?> MaxVersionAsync(ISqlStatementSession db, string customer, CancellationToken ct);

    [SqlQuery("SELECT CAST(max(version) AS bigint) FROM key_orders WHERE customer = @customer")]
    public static partial Task<long> MaxVersionOrThrowAsync(ISqlStatementSession db, string customer, CancellationToken ct);

    [SqlQuery("SELECT EXISTS (SELECT 1 FROM key_orders WHERE customer = @customer)")]
    public static partial Task<bool> AnyOfAsync(ISqlStatementSession db, string customer, CancellationToken ct);

    [SqlQuery("SELECT status FROM key_orders WHERE id = @id")]
    public static partial Task<KeyOrderStatus> StatusOfAsync(ISqlStatementSession db, Guid id, CancellationToken ct);

    [SqlQuery("SELECT shipped_at FROM key_orders WHERE id = @id")]
    public static partial Task<DateTimeOffset?> ShippedAtAsync(ISqlStatementSession db, Guid id, CancellationToken ct);

    [SqlQuery("SELECT customer FROM key_orders WHERE id = @id")]
    public static partial Task<string?> CustomerOfAsync(ISqlStatementSession db, Guid id, CancellationToken ct);

    [SqlQuery("SELECT customer FROM key_orders WHERE customer = @customer")]
    public static partial Task<string> OnlyCustomerAsync(ISqlStatementSession db, string customer, CancellationToken ct);

    [SqlQuery("SELECT id FROM key_orders WHERE customer = @customer ORDER BY id")]
    public static partial Task<List<Guid>> IdsOfAsync(ISqlStatementSession db, string customer, CancellationToken ct);

    [SqlQuery("SELECT shipped_at FROM key_orders WHERE customer = @customer ORDER BY id")]
    public static partial Task<List<DateTimeOffset?>> ShippedOfAsync(ISqlStatementSession db, string customer, CancellationToken ct);

    [SqlQuery("SELECT id, customer FROM key_orders WHERE id = @id")]
    public static partial Task<Guid> TwoColumnsAsync(ISqlStatementSession db, Guid id, CancellationToken ct);

    // A RETURNING returns rows: the int is the value returned, not the rows changed (FR-021).
    [SqlQuery("UPDATE key_orders SET customer = customer WHERE id = @id RETURNING version")]
    public static partial Task<int> TouchReturningVersionAsync(ISqlStatementSession db, Guid id, CancellationToken ct);

    [SqlQuery("UPDATE key_orders SET customer = customer WHERE customer = @customer RETURNING id, customer, status, shipped_at, version")]
    public static partial Task<List<KeyOrder>> TouchReturningRowsAsync(ISqlStatementSession db, string customer, CancellationToken ct);

    [SqlQuery("UPDATE key_orders SET customer = customer WHERE customer = @customer")]
    public static partial Task<int> TouchAsync(ISqlStatementSession db, string customer, CancellationToken ct);

    [SqlQuery("DELETE FROM key_orders WHERE customer = @customer")]
    public static partial Task DeleteOfAsync(ISqlStatementSession db, string customer, CancellationToken ct);

    [SqlQuery("SELECT id, customer, status, shipped_at, version FROM key_orders WHERE id = @id")]
    public static partial Task<KeyOrder> GetAsync(ISqlStatementSession db, Guid id, CancellationToken ct);

    [SqlQuery("SELECT id, customer, status, shipped_at FROM key_orders WHERE customer = @customer ORDER BY id")]
    public static partial Task<List<KeyOrderSummary>> SummariesOfAsync(ISqlStatementSession db, string customer, CancellationToken ct);

    [SqlQuery("SELECT id, customer AS ordered_by FROM key_orders WHERE id = @id")]
    public static partial Task<KeyOrderOrderer?> LineAsync(ISqlStatementSession db, Guid id, CancellationToken ct);

    [SqlQuery("SELECT id, customer AS ordered_by FROM key_orders WHERE id = @id")]
    public static partial Task<KeyOrderOrderer> LineOrThrowAsync(ISqlStatementSession db, Guid id, CancellationToken ct);

    [SqlQuery("SELECT id, customer, status FROM key_orders WHERE customer = @customer")]
    public static partial Task<List<KeyOrderSummary>> SummariesWithoutShippedAtAsync(ISqlStatementSession db, string customer, CancellationToken ct);

    [SqlQuery("SELECT id, customer, status, shipped_at, version FROM key_orders WHERE customer = @customer")]
    public static partial Task<List<KeyOrderSummary>> SummariesWithVersionAsync(ISqlStatementSession db, string customer, CancellationToken ct);

    [SqlQuery("SELECT id FROM key_orders WHERE id = @id")]
    public static partial Task<TypedOrderId?> TypedIdAsync(ISqlStatementSession db, Guid id, CancellationToken ct);

    [SqlQuery("INSERT INTO key_orders (id, customer, status, version) VALUES (@id, @customer, 'Open', 0) RETURNING id")]
    public static partial Task<TypedOrderId> CreateAsync(ISqlStatementSession db, Guid id, string customer, CancellationToken ct);

    [SqlQuery("SELECT @day AS day")]
    public static partial Task<DateOnly> DayAsync(ISqlStatementSession db, DateOnly day, CancellationToken ct);

    [SqlQuery("SELECT customer, count(*) AS orders FROM key_orders WHERE customer = @customer GROUP BY customer")]
    public static partial Task<KeyOrderCount?> CountRowAsync(ISqlStatementSession db, string customer, CancellationToken ct);

    // A plain row type through query variants (spec 0044).
    [SqlQuery("SELECT id, customer, status, shipped_at FROM key_orders WHERE (@customer IS NULL OR customer = @customer) AND (@status IS NULL OR status = @status) ORDER BY id")]
    public static partial Task<List<KeyOrderSummary>> SummariesWhereAsync(ISqlStatementSession db, string? customer, KeyOrderStatus? status, CancellationToken ct);

    // A single value through query variants (spec 0044), and the SQL as written.
    private const string Counted = "SELECT count(*) FROM key_orders WHERE (@customer IS NULL OR customer = @customer) AND (@status IS NULL OR status = @status)";

    [SqlQuery(Counted)]
    public static partial Task<long> CountWhereAsync(ISqlStatementSession db, string? customer, KeyOrderStatus? status, CancellationToken ct);

    [SqlQuery(Counted, FoldOptionalFilters = false)]
    public static partial Task<long> CountWhereAsWrittenAsync(ISqlStatementSession db, string? customer, KeyOrderStatus? status, CancellationToken ct);
}
