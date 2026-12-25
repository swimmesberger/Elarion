using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Configs;
using Elarion.Abstractions.Paging;
using Elarion.Paging;
using Elarion.Sql;
using Elarion.Sql.PostgreSql;
using Npgsql;
using Testcontainers.PostgreSql;

namespace Elarion.Benchmarks.SqlMapping;

// Paging on the SQL session (spec 0031) against the hand-written paged statements it replaces, on real PostgreSQL
// (Testcontainers; requires a Docker-compatible runtime), over 10,000 rows with an index on the sort. The hand-written
// offset page counts and reads with two statements one after another, where the session sends both in one round trip
// (spec 0103); the hand-written keyset page seeks from values it already holds, so the difference is what the session
// adds: the sort lookup, the derived table, and the cursor it decodes and encodes. The gate (plan 0031): not slower than
// by hand, and the allocation difference is the cursors, the page envelope and the text composed for the count and the sort.
//
//   dotnet run --project tests/Elarion.Benchmarks -c Release -- --filter "*SqlPaging*"
[MemoryDiagnoser]
[SimpleJob(warmupCount: 3, iterationCount: 10)]
[GroupBenchmarksBy(BenchmarkLogicalGroupRule.ByCategory)]
[CategoriesColumn]
public class PostgreSqlSqlPagingBenchmarks {
    private const int Size = 20;
    private const int PageNumber = 11;

    private static readonly SqlSortMap<BenchPageRow> Sort = SqlSortMap<BenchPageRow>
        .CreateBuilder("createdAt", BenchPageRow.SortBy.CreatedAt, SortDirection.Descending)
        .ThenBy(BenchPageRow.SortBy.Id, SortDirection.Descending)
        .Add("name", BenchPageRow.SortBy.Name).ThenBy(BenchPageRow.SortBy.Id)
        .Build();

    private PostgreSqlContainer _container = null!;
    private NpgsqlConnection _connection = null!;
    private ISqlSession _db = null!;
    private OffsetPageRequest _offsetRequest = null!;
    private KeysetPageRequest _keysetRequest = null!;
    private DateTimeOffset _afterCreatedAt;
    private Guid _afterId;

    [GlobalSetup]
    public void Setup() {
        _container = new PostgreSqlBuilder("postgres:17-alpine").Build();
        _container.StartAsync().GetAwaiter().GetResult();

        _connection = new NpgsqlConnection(_container.GetConnectionString());
        _connection.Open();
        _db = _connection.AsSqlSession(batchDriver: PostgreSqlBatchDriver.Instance);
        using (var create = new NpgsqlCommand(
                   """
                   CREATE TABLE page_rows (
                       id uuid PRIMARY KEY,
                       name text NOT NULL,
                       created_at timestamptz NOT NULL
                   );
                   CREATE INDEX page_rows_created ON page_rows (created_at, id);
                   """, _connection)) {
            create.ExecuteNonQuery();
        }

        var start = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        _db.InsertManyAsync(Enumerable.Range(0, 10_000).Select(i => new BenchPageRow {
            Id = Guid.CreateVersion7(), Name = "row " + i, CreatedAt = start.AddSeconds(i)
        })).GetAwaiter().GetResult();
        using (var analyze = new NpgsqlCommand("ANALYZE page_rows", _connection)) analyze.ExecuteNonQuery();

        _offsetRequest = new OffsetPageRequest { Page = PageNumber, Size = Size, Sort = "-createdAt" };
        var first = _db.QueryKeysetPageAsync<BenchPageRow>(
            $"{BenchPageRow.Select}", new KeysetPageRequest { Size = Size }, Sort).GetAwaiter().GetResult();
        _keysetRequest = new KeysetPageRequest { After = first.EndCursor, Size = Size };
        _afterCreatedAt = first.Items[^1].CreatedAt;
        _afterId = first.Items[^1].Id;
    }

    [GlobalCleanup]
    public void Cleanup() {
        _connection.Dispose();
        _container.DisposeAsync().AsTask().GetAwaiter().GetResult();
    }

    [Benchmark(Baseline = true)]
    [BenchmarkCategory("Offset")]
    public async Task<OffsetPage<BenchPageRow>> OffsetHandWritten() {
        var total = await _db.QueryValueAsync<long>($"SELECT count(*) FROM page_rows");
        var offset = (PageNumber - 1) * Size;
        var items = await _db.QueryAsync<BenchPageRow>(
            $"{BenchPageRow.Select} ORDER BY created_at DESC, id DESC LIMIT {Size} OFFSET {offset}");
        return new OffsetPage<BenchPageRow> {
            Items = items, Page = PageNumber, Size = Size, Total = (int)total, HasNext = offset + items.Count < total,
            HasPrevious = offset > 0
        };
    }

    [Benchmark]
    [BenchmarkCategory("Offset")]
    public async Task<OffsetPage<BenchPageRow>> OffsetOnTheSession() {
        return await _db.QueryOffsetPageAsync<BenchPageRow>($"{BenchPageRow.Select}", _offsetRequest, Sort);
    }

    [Benchmark(Baseline = true)]
    [BenchmarkCategory("Keyset")]
    public async Task<List<BenchPageRow>> KeysetHandWritten() {
        // One row past the page tells whether there is a next one.
        return await _db.QueryAsync<BenchPageRow>(
            $"""
             {BenchPageRow.Select} WHERE (created_at, id) < ({_afterCreatedAt}, {_afterId})
             ORDER BY created_at DESC, id DESC LIMIT {Size + 1}
             """);
    }

    [Benchmark]
    [BenchmarkCategory("Keyset")]
    public async Task<Page<BenchPageRow>> KeysetOnTheSession() {
        return await _db.QueryKeysetPageAsync<BenchPageRow>($"{BenchPageRow.Select}", _keysetRequest, Sort);
    }
}

/// <summary>The row of the paging benchmarks.</summary>
[SqlRecord("page_rows")]
public sealed partial record BenchPageRow {
    [SqlKey] public required Guid Id { get; init; }

    public required string Name { get; init; }

    public required DateTimeOffset CreatedAt { get; init; }
}
