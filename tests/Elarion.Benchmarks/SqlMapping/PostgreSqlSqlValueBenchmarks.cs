using BenchmarkDotNet.Attributes;
using Dapper;
using Elarion.Sql;
using Npgsql;
using Testcontainers.PostgreSql;

namespace Elarion.Benchmarks.SqlMapping;

// Reading one value against real PostgreSQL (Testcontainers; requires a Docker-compatible runtime), gating spec 0048,
// SC-002: QueryValueAsync reads through a data reader and must allocate no more than the ExecuteScalar path it
// replaced, written here by hand as ExecuteScalarAsync<T> ran it. Spec 0047, SC-002: the same value read through a
// declared query must allocate no more than QueryValueAsync.
//
//   dotnet run --project tests/Elarion.Benchmarks -c Release -- --filter "*SqlValue*"
[MemoryDiagnoser]
[SimpleJob(warmupCount: 3, iterationCount: 10)]
public class PostgreSqlSqlValueBenchmarks {
    private const string CountSql = "SELECT count(*) FROM value_rows WHERE quantity > $1";

    private PostgreSqlContainer _container = null!;
    private NpgsqlConnection _connection = null!;
    private ISqlSession _db = null!;
    private readonly int _threshold = 10;

    [GlobalSetup]
    public void Setup() {
        _container = new PostgreSqlBuilder("postgres:17-alpine").Build();
        _container.StartAsync().GetAwaiter().GetResult();
        _connection = new NpgsqlConnection(_container.GetConnectionString());
        _connection.Open();
        _db = _connection.AsSqlSession();
        using var command = new NpgsqlCommand(
            "CREATE TABLE value_rows (id int PRIMARY KEY, quantity int NOT NULL); "
            + "INSERT INTO value_rows SELECT i, i % 100 FROM generate_series(1, 1000) AS i;", _connection);
        command.ExecuteNonQuery();
    }

    [GlobalCleanup]
    public void Cleanup() {
        _connection.Dispose();
        _container.DisposeAsync().AsTask().GetAwaiter().GetResult();
    }

    [Benchmark(Baseline = true)]
    public async Task<long> FormerExecuteScalarPath() {
        await using var command = new NpgsqlCommand(CountSql, _connection);
        command.Parameters.Add(new NpgsqlParameter { Value = _threshold });
        var value = await command.ExecuteScalarAsync();
        return value is long count ? count : default;
    }

    [Benchmark]
    public async Task<long> QueryValueAsync() {
        return await _db.QueryValueAsync<long>($"SELECT count(*) FROM value_rows WHERE quantity > {_threshold}");
    }

    [Benchmark]
    public async Task<long> DeclaredQuery() {
        return await SqlValueQueries.CountAboveAsync(_db, _threshold, CancellationToken.None);
    }

    [Benchmark]
    public async Task<long> Dapper() {
        return await _connection.ExecuteScalarAsync<long>(
            "SELECT count(*) FROM value_rows WHERE quantity > @threshold", new { threshold = _threshold });
    }
}

/// <summary>The value the benchmarks read, as a declared query answers it (spec 0047).</summary>
public static partial class SqlValueQueries {
    [SqlQuery("SELECT count(*) FROM value_rows WHERE quantity > @threshold")]
    public static partial Task<long> CountAboveAsync(ISqlStatementSession db, int threshold, CancellationToken ct);
}
