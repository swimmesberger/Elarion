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
/// Declared queries of spec 0103, each declared on the session and in a batch over one text, so a test compares the two
/// answers. The SQL is portable, so SQLite and PostgreSQL answer alike.
/// </summary>
public static partial class BatchQueries {
    private const string RowsSql = "SELECT id, run, name, amount FROM batch_rows WHERE run = @run ORDER BY name";
    private const string RowSql = "SELECT id, run, name, amount FROM batch_rows WHERE run = @run AND name = @name";
    private const string AmountSql = "SELECT id, amount FROM batch_rows WHERE run = @run AND name = @name";
    private const string CountSql = "SELECT count(*) FROM batch_rows WHERE run = @run";
    private const string NameSql = "SELECT name FROM batch_rows WHERE run = @run AND name = @name";
    private const string NamesSql = "SELECT name FROM batch_rows WHERE run = @run ORDER BY name";
    private const string BigNamesSql =
        "SELECT CASE WHEN amount > 1 THEN name END FROM batch_rows WHERE run = @run ORDER BY name";
    private const string SummariesSql = "SELECT name, amount FROM batch_rows WHERE run = @run ORDER BY name";
    private const string SummarySql = "SELECT name, amount FROM batch_rows WHERE run = @run AND name = @name";
    private const string TotalSql = "SELECT run, CAST(sum(amount) AS bigint) AS total FROM batch_rows WHERE run = @run GROUP BY run";
    private const string AddSql = "UPDATE batch_rows SET amount = amount + @by WHERE run = @run";
    private const string AddReturningSql =
        "UPDATE batch_rows SET amount = amount + @by WHERE run = @run AND name = @name RETURNING amount";
    private const string DeleteSql = "DELETE FROM batch_rows WHERE run = @run AND name = @name";
    private const string SearchSql = """
        SELECT id, run, name, amount FROM batch_rows
        WHERE run = @run AND (@name IS NULL OR name = @name) AND (@atLeast IS NULL OR amount >= @atLeast)
        ORDER BY name
        """;

    [SqlQuery(RowsSql)]
    public static partial Task<List<BatchRow>> Rows(ISqlStatementSession db, string run, CancellationToken ct);

    [SqlQuery(RowsSql)]
    public static partial SqlBatchResult<List<BatchRow>> Rows(SqlBatch batch, string run);

    [SqlQuery(RowSql)]
    public static partial Task<BatchRow?> Find(ISqlStatementSession db, string run, string name, CancellationToken ct);

    [SqlQuery(RowSql)]
    public static partial SqlBatchResult<BatchRow?> Find(SqlBatch batch, string run, string name);

    [SqlQuery(RowSql)]
    public static partial Task<BatchRow> Get(ISqlStatementSession db, string run, string name, CancellationToken ct);

    [SqlQuery(RowSql)]
    public static partial SqlBatchResult<BatchRow> Get(SqlBatch batch, string run, string name);

    [SqlQuery(AmountSql)]
    public static partial Task<BatchAmount?> FindAmount(ISqlStatementSession db, string run, string name, CancellationToken ct);

    [SqlQuery(AmountSql)]
    public static partial SqlBatchResult<BatchAmount?> FindAmount(SqlBatch batch, string run, string name);

    [SqlQuery(CountSql)]
    public static partial Task<long> Count(ISqlStatementSession db, string run, CancellationToken ct);

    [SqlQuery(CountSql)]
    public static partial SqlBatchResult<long> Count(SqlBatch batch, string run);

    [SqlQuery(NameSql)]
    public static partial Task<string?> NameOrNull(ISqlStatementSession db, string run, string name, CancellationToken ct);

    [SqlQuery(NameSql)]
    public static partial SqlBatchResult<string?> NameOrNull(SqlBatch batch, string run, string name);

    [SqlQuery(NamesSql)]
    public static partial Task<List<string>> Names(ISqlStatementSession db, string run, CancellationToken ct);

    [SqlQuery(NamesSql)]
    public static partial SqlBatchResult<List<string>> Names(SqlBatch batch, string run);

    [SqlQuery(BigNamesSql)]
    public static partial Task<List<string?>> BigNames(ISqlStatementSession db, string run, CancellationToken ct);

    [SqlQuery(BigNamesSql)]
    public static partial SqlBatchResult<List<string?>> BigNames(SqlBatch batch, string run);

    [SqlQuery(SummariesSql)]
    public static partial Task<List<BatchSummary>> Summaries(ISqlStatementSession db, string run, CancellationToken ct);

    [SqlQuery(SummariesSql)]
    public static partial SqlBatchResult<List<BatchSummary>> Summaries(SqlBatch batch, string run);

    [SqlQuery(SummarySql)]
    public static partial Task<BatchSummary?> FindSummary(ISqlStatementSession db, string run, string name, CancellationToken ct);

    [SqlQuery(SummarySql)]
    public static partial SqlBatchResult<BatchSummary?> FindSummary(SqlBatch batch, string run, string name);

    [SqlQuery(SummarySql)]
    public static partial SqlBatchResult<BatchSummary> GetSummary(SqlBatch batch, string run, string name);

    [SqlQuery(TotalSql)]
    public static partial Task<BatchTotal?> Total(ISqlStatementSession db, string run, CancellationToken ct);

    [SqlQuery(TotalSql)]
    public static partial SqlBatchResult<BatchTotal?> Total(SqlBatch batch, string run);

    [SqlQuery(AddSql)]
    public static partial SqlBatchResult<int> Add(SqlBatch batch, string run, int by);

    [SqlQuery(AddReturningSql)]
    public static partial SqlBatchResult<int?> AddReturning(SqlBatch batch, string run, string name, int by);

    [SqlQuery("INSERT INTO batch_rows (id, run, name, amount) VALUES (@id, @run, @name, 0)")]
    public static partial SqlBatchResult<int> Insert(SqlBatch batch, Guid id, string run, string name);

    [SqlQuery(DeleteSql)]
    public static partial SqlBatchResult Delete(this SqlBatch batch, string run, string name);

    [SqlQuery(SearchSql)]
    public static partial Task<List<BatchRow>> Search(ISqlStatementSession db, string run, string? name, int? atLeast, CancellationToken ct);

    [SqlQuery(SearchSql)]
    public static partial SqlBatchResult<List<BatchRow>> Search(SqlBatch batch, string run, string? name, int? atLeast);

    // A provider with arrays only (spec 0102).
    [SqlQuery("SELECT name FROM batch_rows WHERE run = @run AND amount = ANY(@amounts) ORDER BY name")]
    public static partial SqlBatchResult<List<string>> WithAmounts(SqlBatch batch, string run, IReadOnlyList<int> amounts);
}
