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
    public static partial SqlQuery<int> LettersOf(string customer);

    [SqlQuery("SELECT count(*) FROM key_orders WHERE customer = @customer")]
    public static partial SqlQuery<long> CountOf(string customer);

    [SqlQuery("SELECT CAST(max(version) AS bigint) FROM key_orders WHERE customer = @customer")]
    public static partial SqlQuery<long?> MaxVersion(string customer);

    [SqlQuery("SELECT CAST(max(version) AS bigint) FROM key_orders WHERE customer = @customer")]
    public static partial SqlQuery<long> MaxVersionOrThrow(string customer);

    [SqlQuery("SELECT EXISTS (SELECT 1 FROM key_orders WHERE customer = @customer)")]
    public static partial SqlQuery<bool> AnyOf(string customer);

    [SqlQuery("SELECT status FROM key_orders WHERE id = @id")]
    public static partial SqlQuery<KeyOrderStatus> StatusOf(Guid id);

    [SqlQuery("SELECT shipped_at FROM key_orders WHERE id = @id")]
    public static partial SqlQuery<DateTimeOffset?> ShippedAt(Guid id);

    [SqlQuery("SELECT customer FROM key_orders WHERE id = @id")]
    public static partial SqlQuery<string?> CustomerOf(Guid id);

    [SqlQuery("SELECT customer FROM key_orders WHERE customer = @customer")]
    public static partial SqlQuery<string> OnlyCustomer(string customer);

    [SqlQuery("SELECT id FROM key_orders WHERE customer = @customer ORDER BY id")]
    public static partial SqlQuery<List<Guid>> IdsOf(string customer);

    [SqlQuery("SELECT shipped_at FROM key_orders WHERE customer = @customer ORDER BY id")]
    public static partial SqlQuery<List<DateTimeOffset?>> ShippedOf(string customer);

    [SqlQuery("SELECT id, customer FROM key_orders WHERE id = @id")]
    public static partial SqlQuery<Guid> TwoColumns(Guid id);

    // A RETURNING returns rows: the int is the value returned, not the rows changed (FR-021).
    [SqlQuery("UPDATE key_orders SET customer = customer WHERE id = @id RETURNING version")]
    public static partial SqlQuery<int> TouchReturningVersion(Guid id);

    [SqlQuery("UPDATE key_orders SET customer = customer WHERE customer = @customer RETURNING id, customer, status, shipped_at, version")]
    public static partial SqlQuery<List<KeyOrder>> TouchReturningRows(string customer);

    [SqlQuery("UPDATE key_orders SET customer = customer WHERE customer = @customer")]
    public static partial SqlQuery<int> Touch(string customer);

    [SqlQuery("DELETE FROM key_orders WHERE customer = @customer")]
    public static partial SqlQuery DeleteOf(string customer);

    [SqlQuery("SELECT id, customer, status, shipped_at, version FROM key_orders WHERE id = @id")]
    public static partial SqlQuery<KeyOrder> Get(Guid id);

    [SqlQuery("SELECT id, customer, status, shipped_at FROM key_orders WHERE customer = @customer ORDER BY id")]
    public static partial SqlQuery<List<KeyOrderSummary>> SummariesOf(string customer);

    [SqlQuery("SELECT id, customer AS ordered_by FROM key_orders WHERE id = @id")]
    public static partial SqlQuery<KeyOrderOrderer?> Line(Guid id);

    [SqlQuery("SELECT id, customer AS ordered_by FROM key_orders WHERE id = @id")]
    public static partial SqlQuery<KeyOrderOrderer> LineOrThrow(Guid id);

    [SqlQuery("SELECT id, customer, status FROM key_orders WHERE customer = @customer")]
    public static partial SqlQuery<List<KeyOrderSummary>> SummariesWithoutShippedAt(string customer);

    [SqlQuery("SELECT id, customer, status, shipped_at, version FROM key_orders WHERE customer = @customer")]
    public static partial SqlQuery<List<KeyOrderSummary>> SummariesWithVersion(string customer);

    [SqlQuery("SELECT id FROM key_orders WHERE id = @id")]
    public static partial SqlQuery<TypedOrderId?> TypedId(Guid id);

    [SqlQuery("INSERT INTO key_orders (id, customer, status, version) VALUES (@id, @customer, 'Open', 0) RETURNING id")]
    public static partial SqlQuery<TypedOrderId> Create(Guid id, string customer);

    [SqlQuery("SELECT @day AS day")]
    public static partial SqlQuery<DateOnly> Day(DateOnly day);

    [SqlQuery("SELECT customer, count(*) AS orders FROM key_orders WHERE customer = @customer GROUP BY customer")]
    public static partial SqlQuery<KeyOrderCount?> CountRow(string customer);

    // A plain row type through query variants (spec 0044).
    [SqlQuery("SELECT id, customer, status, shipped_at FROM key_orders WHERE (@customer IS NULL OR customer = @customer) AND (@status IS NULL OR status = @status) ORDER BY id")]
    public static partial SqlQuery<List<KeyOrderSummary>> SummariesWhere(string? customer, KeyOrderStatus? status);

    // A single value through query variants (spec 0044), and the SQL as written.
    private const string Counted = "SELECT count(*) FROM key_orders WHERE (@customer IS NULL OR customer = @customer) AND (@status IS NULL OR status = @status)";

    [SqlQuery(Counted)]
    public static partial SqlQuery<long> CountWhere(string? customer, KeyOrderStatus? status);

    [SqlQuery(Counted, FoldOptionalFilters = false)]
    public static partial SqlQuery<long> CountWhereAsWritten(string? customer, KeyOrderStatus? status);
}
