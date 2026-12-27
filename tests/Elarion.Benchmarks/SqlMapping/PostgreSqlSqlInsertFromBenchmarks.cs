using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Engines;
using Elarion.Sql;
using Npgsql;
using Testcontainers.PostgreSql;

namespace Elarion.Benchmarks.SqlMapping;

// The insert from a query (ADR-0250) against the same statement written by hand with its columns in order, on real
// PostgreSQL (Testcontainers; requires a Docker-compatible runtime), or the server ELARION_BENCH_POSTGRES names by
// connection string. One iteration publishes 100,000 rows of an import table into an empty table. The hand-written
// statement is the baseline: what the tier adds is the text around the query, which the planner flattens (SC-002).
//
//   dotnet run --project tests/Elarion.Benchmarks -c Release -- --filter "*SqlInsertFrom*"
[MemoryDiagnoser]
[SimpleJob(RunStrategy.Monitoring, warmupCount: 2, iterationCount: 20, invocationCount: 1)]
public class PostgreSqlSqlInsertFromBenchmarks {
    private const int Rows = 100_000;

    private static readonly Guid Import = Guid.CreateVersion7();

    private PostgreSqlContainer? _container;
    private NpgsqlConnection _connection = null!;
    private ISqlSession _db = null!;

    [GlobalSetup]
    public async Task Setup() {
        var connectionString = Environment.GetEnvironmentVariable("ELARION_BENCH_POSTGRES");
        if (string.IsNullOrEmpty(connectionString)) {
            _container = new PostgreSqlBuilder("postgres:17-alpine").Build();
            await _container.StartAsync();
            connectionString = _container.GetConnectionString();
        }

        _connection = new NpgsqlConnection(connectionString);
        await _connection.OpenAsync();
        _db = _connection.AsSqlSession();
        await _db.ExecuteAsync(
            $"""
             DROP TABLE IF EXISTS bench_import_lines, bench_stock_levels;
             CREATE TABLE bench_import_lines (
                 import_id uuid NOT NULL, line int NOT NULL, sku text NOT NULL, quantity int NOT NULL,
                 price_cents int NOT NULL, PRIMARY KEY (import_id, line));
             CREATE TABLE bench_stock_levels (sku text PRIMARY KEY, quantity int NOT NULL, price_cents int NOT NULL);
             """);
        await _db.CopyInAsync(Enumerable.Range(0, Rows).Select(static i => new BenchImportLine {
            ImportId = Import, Line = i, Sku = "sku-" + i.ToString("D8"), Quantity = i, PriceCents = i
        }));
        await _db.ExecuteAsync($"VACUUM ANALYZE bench_import_lines");
    }

    [IterationSetup]
    public void Truncate() {
        using var truncate = new NpgsqlCommand("TRUNCATE bench_stock_levels; CHECKPOINT", _connection);
        truncate.ExecuteNonQuery();
    }

    [GlobalCleanup]
    public async Task Cleanup() {
        await _connection.DisposeAsync();
        if (_container is not null) await _container.DisposeAsync();
    }

    [Benchmark(Baseline = true)]
    public async Task<int> HandWritten() {
        return await _db.ExecuteAsync(
            $"INSERT INTO bench_stock_levels (sku, quantity, price_cents) SELECT sku, quantity, price_cents FROM bench_import_lines WHERE import_id = {Import}");
    }

    [Benchmark]
    public async Task<long> InsertFrom() {
        return await _db.InsertFromAsync<BenchStockLevel>(
            $"SELECT sku, quantity, price_cents FROM bench_import_lines WHERE import_id = {Import}");
    }

    [Benchmark]
    public async Task<int> HandWrittenMissing() {
        return await _db.ExecuteAsync(
            $"INSERT INTO bench_stock_levels (sku, quantity, price_cents) SELECT sku, quantity, price_cents FROM bench_import_lines WHERE import_id = {Import} ON CONFLICT (sku) DO NOTHING");
    }

    [Benchmark]
    public async Task<long> InsertMissingFrom() {
        return await _db.InsertMissingFromAsync<BenchStockLevel>(
            $"SELECT sku, quantity, price_cents FROM bench_import_lines WHERE import_id = {Import}");
    }
}

[SqlRecord("bench_import_lines")]
public sealed partial record BenchImportLine {
    [SqlKey] public required Guid ImportId { get; init; }

    [SqlKey] public required int Line { get; init; }

    public required string Sku { get; init; }

    public required int Quantity { get; init; }

    public required int PriceCents { get; init; }
}

[SqlRecord("bench_stock_levels")]
public sealed partial record BenchStockLevel {
    [SqlKey] public required string Sku { get; init; }

    public required int Quantity { get; init; }

    public required int PriceCents { get; init; }
}
