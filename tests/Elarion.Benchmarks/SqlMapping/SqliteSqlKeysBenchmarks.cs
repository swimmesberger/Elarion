using BenchmarkDotNet.Attributes;
using Elarion.Sql;
using Microsoft.Data.Sqlite;

namespace Elarion.Benchmarks.SqlMapping;

// The keys ByKeys makes (ADR-0179) on a provider without array parameters: SQLite expands the keys into an IN list, so
// the statement reads every key out of the values ByKeys holds. The gate: binding the keys allocates no copy of them, so
// what a call allocates is the provider's parameters, the text and the rows. In memory, no container needed.
//
//   dotnet run --project tests/Elarion.Benchmarks -c Release -- --filter "*SqliteSqlKeys*"
[MemoryDiagnoser]
[SimpleJob(warmupCount: 3, iterationCount: 10)]
public class SqliteSqlKeysBenchmarks {
    private SqliteConnection _connection = null!;
    private ISqlSession _db = null!;
    private List<long> _ids = null!;
    private List<long> _absent = null!;

    [Params(10, 1000)]
    public int Keys { get; set; }

    [GlobalSetup]
    public void Setup() {
        _connection = new SqliteConnection("Data Source=:memory:");
        _connection.Open();
        _db = _connection.AsSqlSession();
        using (var create = new SqliteCommand("CREATE TABLE key_rows (id INTEGER PRIMARY KEY, name TEXT NOT NULL)",
                   _connection)) {
            create.ExecuteNonQuery();
        }

        for (var id = 1L; id <= Keys; id++)
            _db.InsertAsync(new BenchSqliteKeyRow { Id = id, Name = "row " + id }).GetAwaiter().GetResult();

        _ids = [.. Enumerable.Range(1, Keys).Select(static id => (long)id)];
        _absent = [.. _ids.Select(static id => -id)];
    }

    [GlobalCleanup]
    public void Cleanup() {
        _connection.Dispose();
    }

    [Benchmark]
    public async Task<List<BenchSqliteKeyRow>> FindManyByKeys() {
        return await _db.FindManyAsync(BenchSqliteKeyRow.ByKeys(_ids));
    }

    // Keys no row has: the statement binds every key and deletes nothing, so each iteration measures the same call.
    [Benchmark]
    public async Task<int> DeleteManyByKeys() {
        return await _db.DeleteManyAsync(BenchSqliteKeyRow.ByKeys(_absent));
    }
}

[SqlRecord("key_rows")]
public sealed partial class BenchSqliteKeyRow {
    [SqlKey] public required long Id { get; init; }

    public required string Name { get; init; }
}
