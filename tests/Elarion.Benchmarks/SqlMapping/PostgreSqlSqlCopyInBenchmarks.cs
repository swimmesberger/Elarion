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
// load of `Rows` rows into a truncated table per iteration.
//
//   dotnet run --project tests/Elarion.Benchmarks -c Release -- --filter "*SqlCopyIn*"
[MemoryDiagnoser]
[SimpleJob(RunStrategy.Monitoring, warmupCount: 1, iterationCount: 10, invocationCount: 1)]
public class PostgreSqlSqlCopyInBenchmarks {
    [Params(1_000, 10_000)] public int Rows { get; set; }

    private PostgreSqlContainer? _container;
    private NpgsqlConnection _connection = null!;
    private ISqlSession _db = null!;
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
                   """, _connection)) {
            create.ExecuteNonQuery();
        }

        var now = DateTimeOffset.UtcNow;
        _rows = [
            .. Enumerable.Range(0, Rows).Select(i => new BenchCopyRow {
                Id = Guid.CreateVersion7(), Name = "row " + i, Quantity = i, Price = i * 1.25m, CreatedAt = now,
                Note = i % 2 == 0 ? null : "note"
            })
        ];
    }

    [IterationSetup]
    public void Truncate() {
        using var truncate = new NpgsqlCommand("TRUNCATE copy_rows", _connection);
        truncate.ExecuteNonQuery();
    }

    [GlobalCleanup]
    public void Cleanup() {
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
