using Elarion.Sql;

namespace Elarion.Tests.SqlMapping;

/// <summary>Declared queries with array parameters (spec 0102) over the key statement records.</summary>
public static partial class KeyOrderArrayQueries {
    private const string Columns = "SELECT id, customer, status, shipped_at, version FROM key_orders";

    // The four collections a parameter may be.
    [SqlQuery(Columns + " WHERE id = ANY(@ids) ORDER BY id")]
    public static partial SqlQuery<List<KeyOrder>> InArray(Guid[] ids);

    [SqlQuery(Columns + " WHERE id = ANY(@ids) ORDER BY id")]
    public static partial SqlQuery<List<KeyOrder>> InList(List<Guid> ids);

    [SqlQuery(Columns + " WHERE id = ANY(@ids) ORDER BY id")]
    public static partial SqlQuery<List<KeyOrder>> InReadOnlyList(IReadOnlyList<Guid> ids);

    [SqlQuery(Columns + " WHERE id = ANY(@ids) ORDER BY id")]
    public static partial SqlQuery<List<KeyOrder>> InCollection(IReadOnlyCollection<Guid> ids);

    // Elements that bind converted: a typed id, an enum stored as text, an instant with an offset.
    [SqlQuery(Columns + """
         WHERE id = ANY(@ids) AND status = ANY(@statuses) AND shipped_at = ANY(@instants) ORDER BY id
        """)]
    public static partial SqlQuery<List<KeyOrder>> OfTyped(
        TypedOrderId[] ids, IReadOnlyList<KeyOrderStatus> statuses, List<DateTimeOffset> instants);

    [SqlQuery(Columns + " WHERE customer = @customer AND status <> ALL(@statuses) ORDER BY id")]
    public static partial SqlQuery<List<KeyOrder>> Except(string customer, KeyOrderStatus[] statuses);

    [SqlQuery("""
        SELECT id FROM key_orders
        WHERE id = @id AND ARRAY[customer, status] @> @all AND ARRAY[customer] <@ @among AND ARRAY[customer] && @any
        """)]
    public static partial SqlQuery<Guid?> Matching(Guid id, string[] all, string[] among, string[] any);

    // Several rows from one array per column, a null element for a NULL.
    [SqlQuery("""
        INSERT INTO key_orders (id, customer, status, shipped_at, version)
        SELECT id, @customer, status, shipped_at, 1 FROM unnest(@ids, @statuses, @shippedAt) AS given (id, status, shipped_at)
        """)]
    public static partial SqlQuery<int> InsertAll(
        string customer, IReadOnlyList<TypedOrderId> ids, KeyOrderStatus[] statuses, DateTimeOffset?[] shippedAt);

    // An optional filter over an array, folded and as one text.
    private const string SearchSql = Columns
                                  + " WHERE customer = @customer AND (@statuses IS NULL OR status = ANY(@statuses)) ORDER BY id";

    [SqlQuery(SearchSql)]
    public static partial SqlQuery<List<KeyOrder>> Search(
        string customer, IReadOnlyCollection<KeyOrderStatus>? statuses);

    [SqlQuery(SearchSql, FoldOptionalFilters = false)]
    public static partial SqlQuery<List<KeyOrder>> SearchAsWritten(
        string customer, IReadOnlyCollection<KeyOrderStatus>? statuses);

    // Every scalar an element may be, and elements that may be null.
    [SqlQuery("""
        SELECT concat_ws(' ', pg_typeof(@bools), pg_typeof(@shorts), pg_typeof(@ints), pg_typeof(@longs), pg_typeof(@floats),
                         pg_typeof(@doubles), pg_typeof(@decimals), pg_typeof(@strings), pg_typeof(@binaries),
                         pg_typeof(@dates), pg_typeof(@times), pg_typeof(@spans), pg_typeof(@timestamps))
        """)]
    public static partial SqlQuery<string> Types(
        bool[] bools, short[] shorts, int[] ints, long[] longs, float[] floats,
        double[] doubles, decimal[] decimals, string[] strings, byte[][] binaries, DateOnly[] dates, TimeOnly[] times,
        TimeSpan[] spans, DateTime[] timestamps);

    [SqlQuery("""
        SELECT concat_ws(' ', array_to_string(@ints, ',', 'null'), array_to_string(@strings, ',', 'null'),
                         array_to_string(@statuses, ',', 'null'), array_to_string(@priorities, ',', 'null'),
                         array_to_string(@codes, ',', 'null'))
        """)]
    public static partial SqlQuery<string> NullElements(
        int?[] ints, List<string?> strings, KeyOrderStatus?[] statuses, TypedPriority?[] priorities, IReadOnlyList<CustomerCode?> codes);
}
