using Elarion.Sql;

namespace Elarion.Tests.SqlMapping;

/// <summary>A struct record over the batch tests' table, answered as <c>T?</c> as well.</summary>
[SqlRecord("batch_rows")]
public readonly partial record struct BatchAmount {
    [SqlKey] public required Guid Id { get; init; }

    public required int Amount { get; init; }
}

/// <summary>A plain row type read through its constructor.</summary>
public sealed record BatchSummary(string Name, int Amount);

/// <summary>A plain row type that is a struct, answered as <c>T?</c>.</summary>
public readonly record struct BatchTotal(string Run, long Total);

/// <summary>
/// Declared queries of spec 0103, each run on the session and in a batch, so a test compares the two answers. The SQL is
/// portable, so SQLite and PostgreSQL answer alike.
/// </summary>
public static partial class BatchQueries {
    [SqlQuery("SELECT id, run, name, amount FROM batch_rows WHERE run = @run ORDER BY name")]
    public static partial SqlQuery<List<BatchRow>> Rows(string run);

    [SqlQuery("SELECT id, run, name, amount FROM batch_rows WHERE run = @run AND name = @name")]
    public static partial SqlQuery<BatchRow?> Find(string run, string name);

    [SqlQuery("SELECT id, run, name, amount FROM batch_rows WHERE run = @run AND name = @name")]
    public static partial SqlQuery<BatchRow> Get(string run, string name);

    [SqlQuery("SELECT id, amount FROM batch_rows WHERE run = @run AND name = @name")]
    public static partial SqlQuery<BatchAmount?> FindAmount(string run, string name);

    [SqlQuery("SELECT count(*) FROM batch_rows WHERE run = @run")]
    public static partial SqlQuery<long> Count(string run);

    [SqlQuery("SELECT name FROM batch_rows WHERE run = @run AND name = @name")]
    public static partial SqlQuery<string?> NameOrNull(string run, string name);

    [SqlQuery("SELECT name FROM batch_rows WHERE run = @run ORDER BY name")]
    public static partial SqlQuery<List<string>> Names(string run);

    [SqlQuery("SELECT CASE WHEN amount > 1 THEN name END FROM batch_rows WHERE run = @run ORDER BY name")]
    public static partial SqlQuery<List<string?>> BigNames(string run);

    [SqlQuery("SELECT name, amount FROM batch_rows WHERE run = @run ORDER BY name")]
    public static partial SqlQuery<List<BatchSummary>> Summaries(string run);

    [SqlQuery("SELECT name, amount FROM batch_rows WHERE run = @run AND name = @name")]
    public static partial SqlQuery<BatchSummary?> FindSummary(string run, string name);

    [SqlQuery("SELECT name, amount FROM batch_rows WHERE run = @run AND name = @name")]
    public static partial SqlQuery<BatchSummary> GetSummary(string run, string name);

    [SqlQuery("SELECT run, CAST(sum(amount) AS bigint) AS total FROM batch_rows WHERE run = @run GROUP BY run")]
    public static partial SqlQuery<BatchTotal?> Total(string run);

    [SqlQuery("UPDATE batch_rows SET amount = amount + @by WHERE run = @run")]
    public static partial SqlQuery<int> Add(string run, int by);

    [SqlQuery("UPDATE batch_rows SET amount = amount + @by WHERE run = @run AND name = @name RETURNING amount")]
    public static partial SqlQuery<int?> AddReturning(string run, string name, int by);

    [SqlQuery("INSERT INTO batch_rows (id, run, name, amount) VALUES (@id, @run, @name, 0)")]
    public static partial SqlQuery<int> Insert(Guid id, string run, string name);

    [SqlQuery("DELETE FROM batch_rows WHERE run = @run AND name = @name")]
    public static partial SqlQuery Delete(string run, string name);

    [SqlQuery("""
        SELECT id, run, name, amount FROM batch_rows
        WHERE run = @run AND (@name IS NULL OR name = @name) AND (@atLeast IS NULL OR amount >= @atLeast)
        ORDER BY name
        """)]
    public static partial SqlQuery<List<BatchRow>> Search(string run, string? name, int? atLeast);

    // A provider with arrays only (spec 0102).
    [SqlQuery("SELECT name FROM batch_rows WHERE run = @run AND amount = ANY(@amounts) ORDER BY name")]
    public static partial SqlQuery<List<string>> WithAmounts(string run, IReadOnlyList<int> amounts);
}
