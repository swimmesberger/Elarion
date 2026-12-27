using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Engines;
using Elarion.Sql;
using Npgsql;
using NpgsqlTypes;
using Testcontainers.PostgreSql;

// The COPY writer is generated under the PostgreSQL provider only (ADR-0174).
[assembly: UseElarionSql(Provider = SqlProvider.Npgsql)]

namespace Elarion.Benchmarks.SqlMapping;

// CopyInAsync (the generated binary COPY writer, ADR-0174) against InsertManyAsync (one command per row in one
// transaction) and a hand-written NpgsqlBinaryImporter loop as the ceiling, on real PostgreSQL (Testcontainers;
// requires a Docker-compatible runtime), or the server ELARION_BENCH_POSTGRES names by connection string. One whole
// load of `Rows` rows into a truncated table per iteration. CopyInUnderAPolicy loads the same rows as a login without
// SUPERUSER or BYPASSRLS into a table with forced row-level security, where PostgreSQL refuses COPY FROM and the copy
// is staged in a temporary table and moved with INSERT ... SELECT (ADR-0174, amendment of 2026-12-21). CopyInStream
// copies the same rows as an IAsyncEnumerable (ADR-0250), which adds its MoveNextAsync per row.
//
//   dotnet run --project tests/Elarion.Benchmarks -c Release -- --filter "*SqlCopyIn*"
[MemoryDiagnoser]
[SimpleJob(RunStrategy.Monitoring, warmupCount: 1, iterationCount: 10, invocationCount: 1)]
public class PostgreSqlSqlCopyInBenchmarks {
    [Params(10, 1_000, 10_000)] public int Rows { get; set; }

    private PostgreSqlContainer? _container;
    private NpgsqlConnection _connection = null!;
    private NpgsqlConnection _policedConnection = null!;
    private ISqlSession _db = null!;
    private ISqlSession _policed = null!;
    private BenchPolicedRow[] _policedRows = [];
    private BenchCopyRow[] _rows = [];

    [GlobalSetup]
    public void Setup() {
        var connectionString = Environment.GetEnvironmentVariable("ELARION_BENCH_POSTGRES");
        if (string.IsNullOrEmpty(connectionString)) {
            _container = new PostgreSqlBuilder("postgres:17-alpine").Build();
            _container.StartAsync().GetAwaiter().GetResult();
            connectionString = _container.GetConnectionString();
        }

        _connection = new NpgsqlConnection(connectionString);
        _connection.Open();
        _db = _connection.AsSqlSession();
        using (var create = new NpgsqlCommand(
                   """
                   DROP TABLE IF EXISTS copy_rows;
                   CREATE TABLE copy_rows (
                       id uuid PRIMARY KEY,
                       name text NOT NULL,
                       quantity int NOT NULL,
                       price numeric NOT NULL,
                       created_at timestamptz NOT NULL,
                       note text NULL
                   );
                   DROP TABLE IF EXISTS policed_copy_rows;
                   DROP ROLE IF EXISTS bench_policed;
                   CREATE ROLE bench_policed LOGIN PASSWORD 'bench' NOSUPERUSER NOBYPASSRLS;
                   CREATE TABLE policed_copy_rows (LIKE copy_rows INCLUDING ALL);
                   ALTER TABLE policed_copy_rows OWNER TO bench_policed;
                   ALTER TABLE policed_copy_rows ENABLE ROW LEVEL SECURITY;
                   ALTER TABLE policed_copy_rows FORCE ROW LEVEL SECURITY;
                   CREATE POLICY bench_rows ON policed_copy_rows USING (true) WITH CHECK (quantity >= 0);
                   """, _connection)) {
            create.ExecuteNonQuery();
        }

        _policedConnection = new NpgsqlConnection(
            new NpgsqlConnectionStringBuilder(connectionString) { Username = "bench_policed", Password = "bench" }
                .ConnectionString);
        _policedConnection.Open();
        _policed = _policedConnection.AsSqlSession();

        var now = DateTimeOffset.UtcNow;
        _rows = [
            .. Enumerable.Range(0, Rows).Select(i => new BenchCopyRow {
                Id = Guid.CreateVersion7(), Name = "row " + i, Quantity = i, Price = i * 1.25m, CreatedAt = now,
                Note = i % 2 == 0 ? null : "note"
            })
        ];
        _policedRows = [
            .. _rows.Select(static row => new BenchPolicedRow {
                Id = row.Id, Name = row.Name, Quantity = row.Quantity, Price = row.Price, CreatedAt = row.CreatedAt,
                Note = row.Note
            })
        ];
    }

    [IterationSetup]
    public void Truncate() {
        using var truncate = new NpgsqlCommand("TRUNCATE copy_rows, policed_copy_rows", _connection);
        truncate.ExecuteNonQuery();
    }

    [GlobalCleanup]
    public void Cleanup() {
        _policedConnection.Dispose();
        _connection.Dispose();
        _container?.DisposeAsync().AsTask().GetAwaiter().GetResult();
    }

    [Benchmark(Baseline = true)]
    public async Task<int> InsertMany() {
        return await _db.InsertManyAsync(_rows);
    }

    [Benchmark]
    public async Task<long> CopyIn() {
        return await _db.CopyInAsync(_rows);
    }

    [Benchmark]
    public async Task<long> CopyInStream() {
        return await _db.CopyInAsync(Stream(_rows));
    }

    [Benchmark]
    public async Task<long> CopyInUnderAPolicy() {
        return await _policed.CopyInAsync(_policedRows);
    }

#pragma warning disable CS1998 // The rows are at hand: what is measured is the enumeration, not a source.
    private static async IAsyncEnumerable<BenchCopyRow> Stream(BenchCopyRow[] rows) {
        foreach (var row in rows) yield return row;
    }
#pragma warning restore CS1998

    [Benchmark]
    public async Task<ulong> HandWrittenImporter() {
        await using var importer = await _connection.BeginBinaryImportAsync(
            "COPY copy_rows (id, name, quantity, price, created_at, note) FROM STDIN (FORMAT BINARY)");
        foreach (var row in _rows) {
            await importer.StartRowAsync();
            await importer.WriteAsync(row.Id, NpgsqlDbType.Uuid);
            await importer.WriteAsync(row.Name, NpgsqlDbType.Text);
            await importer.WriteAsync(row.Quantity, NpgsqlDbType.Integer);
            await importer.WriteAsync(row.Price, NpgsqlDbType.Numeric);
            await importer.WriteAsync(row.CreatedAt, NpgsqlDbType.TimestampTz);
            if (row.Note is null) await importer.WriteNullAsync();
            else await importer.WriteAsync(row.Note, NpgsqlDbType.Text);
        }

        return await importer.CompleteAsync();
    }
}

[SqlRecord("copy_rows")]
public sealed partial record BenchCopyRow {
    public required Guid Id { get; init; }

    public required string Name { get; init; }

    public int Quantity { get; init; }

    public decimal Price { get; init; }

    public DateTimeOffset CreatedAt { get; init; }

    public string? Note { get; init; }
}

[SqlRecord("policed_copy_rows")]
public sealed partial record BenchPolicedRow {
    public required Guid Id { get; init; }

    public required string Name { get; init; }

    public int Quantity { get; init; }

    public decimal Price { get; init; }

    public DateTimeOffset CreatedAt { get; init; }

    public string? Note { get; init; }
}
