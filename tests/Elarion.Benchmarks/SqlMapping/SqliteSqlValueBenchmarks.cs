using BenchmarkDotNet.Attributes;
using Elarion.Sql;
using Microsoft.Data.Sqlite;

namespace Elarion.Benchmarks.SqlMapping;

// Reading one value from SQLite in memory, gating spec 0048, SC-002 on the second provider: QueryValueAsync must
// allocate no more than the ExecuteScalarAsync<T> it replaced; and spec 0047, SC-002: a declared query no more than
// QueryValueAsync.
//
//   dotnet run --project tests/Elarion.Benchmarks -c Release -- --filter "*SqliteSqlValue*"
[MemoryDiagnoser]
[SimpleJob(warmupCount: 3, iterationCount: 10)]
public class SqliteSqlValueBenchmarks {
    private SqliteConnection _connection = null!;
    private ISqlSession _db = null!;
    private readonly int _threshold = 10;

    [GlobalSetup]
    public void Setup() {
        _connection = new SqliteConnection("Data Source=:memory:");
        _connection.Open();
        _db = _connection.AsSqlSession();
        using var command = new SqliteCommand(
            "CREATE TABLE value_rows (id INTEGER PRIMARY KEY, quantity INTEGER NOT NULL); "
            + "WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM n WHERE i < 1000) "
            + "INSERT INTO value_rows SELECT i, i % 100 FROM n;", _connection);
        command.ExecuteNonQuery();
    }

    [GlobalCleanup]
    public void Cleanup() {
        _connection.Dispose();
    }

    [Benchmark(Baseline = true)]
    public async Task<long> QueryValueAsync() {
        return await _db.QueryValueAsync<long>($"SELECT count(*) FROM value_rows WHERE quantity > {_threshold}");
    }

    [Benchmark]
    public async Task<long> DeclaredQuery() {
        return await _db.RunAsync(SqlValueQueries.CountAbove(_threshold), CancellationToken.None);
    }
}
