using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Engines;
using Elarion.Sql;
using Npgsql;
using Testcontainers.PostgreSql;

namespace Elarion.Benchmarks.SqlMapping;

// UpsertManyAsync (ADR-0289) of a list (one INSERT ... SELECT ... FROM unnest) and of a stream (a staged COPY moved with
// the same clause) against InsertManyAsync with a DO UPDATE suffix, which applies the clause to each row in turn and was
// the only updating upsert of many rows before. Real PostgreSQL (Testcontainers; requires a Docker-compatible runtime), or
// the server ELARION_BENCH_POSTGRES names by connection string. Half of the `Rows` keys are stored, in a table that holds
// 100,000 other rows; each iteration starts from the same table.
//
//   dotnet run --project tests/Elarion.Benchmarks -c Release -- --filter "*SqlUpsertMany*"
[MemoryDiagnoser]
[SimpleJob(RunStrategy.Monitoring, warmupCount: 1, iterationCount: 10, invocationCount: 1)]
public class PostgreSqlSqlUpsertManyBenchmarks {
    private const string Suffix =
        " ON CONFLICT (id) DO UPDATE SET name = EXCLUDED.name, quantity = EXCLUDED.quantity, price = EXCLUDED.price, "
        + "created_at = EXCLUDED.created_at, note = EXCLUDED.note";

    [Params(10, 1_000, 10_000)] public int Rows { get; set; }

    private PostgreSqlContainer? _container;
    private NpgsqlConnection _connection = null!;
    private ISqlSession _db = null!;
    private BenchUpsertRow[] _rows = [];
    private BenchUpsertRow[] _stored = [];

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
        Execute(
            """
            DROP TABLE IF EXISTS upsert_rows;
            CREATE TABLE upsert_rows (
                id uuid PRIMARY KEY,
                name text NOT NULL,
                quantity int NOT NULL,
                price numeric NOT NULL,
                created_at timestamptz NOT NULL,
                note text NULL
            );
            INSERT INTO upsert_rows
            SELECT gen_random_uuid(), 'other ' || i, -1, i, now(), NULL FROM generate_series(1, 100000) AS i;
            """);

        var now = DateTimeOffset.UtcNow;
        _rows = [
            .. Enumerable.Range(0, Rows).Select(i => new BenchUpsertRow {
                Id = Guid.CreateVersion7(), Name = "row " + i, Quantity = i, Price = i * 1.25m, CreatedAt = now,
                Note = i % 2 == 0 ? null : "note"
            })
        ];
        _stored = [.. _rows.Where((_, i) => i % 2 == 0).Select(static row => row with { Name = "stored" })];
    }

    [IterationSetup]
    public void StoreHalf() {
        Execute("DELETE FROM upsert_rows WHERE quantity >= 0");
        Execute("VACUUM ANALYZE upsert_rows");
        _db.CopyInAsync(_stored).GetAwaiter().GetResult();
    }

    [GlobalCleanup]
    public void Cleanup() {
        _connection.Dispose();
        _container?.DisposeAsync().AsTask().GetAwaiter().GetResult();
    }

    [Benchmark(Baseline = true)]
    public async Task<int> InsertManyWithADoUpdateSuffix() {
        return await _db.InsertManyAsync(_rows, Suffix);
    }

    [Benchmark]
    public async Task<int> UpsertMany() {
        return await _db.UpsertManyAsync(_rows);
    }

    [Benchmark]
    public async Task<int> UpsertManyOfAStream() {
        return await _db.UpsertManyAsync(_rows.ToAsyncEnumerable());
    }

    private void Execute(string sql) {
        using var command = new NpgsqlCommand(sql, _connection);
        command.ExecuteNonQuery();
    }
}

[SqlRecord("upsert_rows")]
public sealed partial record BenchUpsertRow {
    [SqlKey] public required Guid Id { get; init; }

    public required string Name { get; init; }

    public int Quantity { get; init; }

    public decimal Price { get; init; }

    public DateTimeOffset CreatedAt { get; init; }

    public string? Note { get; init; }
}
