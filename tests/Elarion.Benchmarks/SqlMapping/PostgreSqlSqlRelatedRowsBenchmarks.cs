using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Configs;
using Elarion.Abstractions.Coordination;
using Elarion.Sql;
using Npgsql;
using Testcontainers.PostgreSql;

namespace Elarion.Benchmarks.SqlMapping;

// Rows and children by keys (spec 0030) against the hand-written statement each replaces, on real PostgreSQL
// (Testcontainers; requires a Docker-compatible runtime). The gate (plan 0030): the generated call allocates no more
// than the hand-written one on the same session surface, and is within noise in time. The hand-written children are
// grouped with ToLookup, the way a handler groups them. The locked find runs on a second connection in a transaction
// held for the whole run, so the locks are re-taken on rows that transaction already holds.
//
// The declared queries (spec 0102) bind the same arrays from a fixed text: their gate is fewer allocations than the
// interpolated statement with SqlArray.Of, for ids bound as they are and for typed ids, which are converted.
//
//   dotnet run --project tests/Elarion.Benchmarks -c Release -- --filter "*RelatedRows*"
[MemoryDiagnoser]
[SimpleJob(warmupCount: 3, iterationCount: 10)]
[GroupBenchmarksBy(BenchmarkLogicalGroupRule.ByCategory)]
[CategoriesColumn]
public class PostgreSqlSqlRelatedRowsBenchmarks {
    private const int Parents = 20;
    private const int ChildrenPerParent = 5;

    private PostgreSqlContainer _container = null!;
    private NpgsqlConnection _connection = null!;
    private ISqlSession _db = null!;
    private NpgsqlConnection _lockingConnection = null!;
    private NpgsqlTransaction _lockingTransaction = null!;
    private ISqlSession _locking = null!;
    private Guid[] _ids = null!;
    private BenchParentId[] _typedIds = null!;
    private BenchParentRow[] _parents = null!;

    [GlobalSetup]
    public void Setup() {
        _container = new PostgreSqlBuilder("postgres:17-alpine").Build();
        _container.StartAsync().GetAwaiter().GetResult();

        _connection = new NpgsqlConnection(_container.GetConnectionString());
        _connection.Open();
        _db = _connection.AsSqlSession();
        using (var create = new NpgsqlCommand(
                   """
                   CREATE TABLE related_parents (
                       id uuid PRIMARY KEY,
                       name text NOT NULL
                   );

                   CREATE TABLE related_children (
                       id uuid PRIMARY KEY,
                       parent_id uuid NOT NULL REFERENCES related_parents (id),
                       name text NOT NULL
                   );

                   CREATE INDEX ON related_children (parent_id);
                   """, _connection)) {
            create.ExecuteNonQuery();
        }

        _parents = new BenchParentRow[Parents];
        for (var p = 0; p < Parents; p++) {
            _parents[p] = _db.InsertAsync(new BenchParentRow { Id = Guid.CreateVersion7(), Name = "parent " + p })
                .GetAwaiter().GetResult();
            for (var c = 0; c < ChildrenPerParent; c++)
                _db.InsertAsync(new BenchChildRow {
                    Id = Guid.CreateVersion7(), ParentId = _parents[p].Id, Name = "child " + c
                }).GetAwaiter().GetResult();
        }

        _ids = [.. _parents.Select(static parent => parent.Id)];
        _typedIds = [.. _ids.Select(static id => new BenchParentId(id))];

        _lockingConnection = new NpgsqlConnection(_container.GetConnectionString());
        _lockingConnection.Open();
        _lockingTransaction = _lockingConnection.BeginTransaction();
        _locking = _lockingConnection.AsSqlSession(_lockingTransaction);
    }

    [GlobalCleanup]
    public void Cleanup() {
        _lockingTransaction.Dispose();
        _lockingConnection.Dispose();
        _connection.Dispose();

        // A container runtime whose API fails once while deleting the container would make BenchmarkDotNet discard
        // the run's measurements; try twice, then report it and leave the container to the runtime.
        for (var attempt = 1; ; attempt++)
            try {
                _container.DisposeAsync().AsTask().GetAwaiter().GetResult();
                return;
            }
            catch (Exception ex) when (attempt < 2 || ex is HttpRequestException) {
                if (attempt >= 2) {
                    Console.Error.WriteLine($"The benchmark container was not removed: {ex.Message}");
                    return;
                }
            }
    }

    [Benchmark(Baseline = true)]
    [BenchmarkCategory("FindMany")]
    public async Task<List<BenchParentRow>> FindManyHandWritten() {
        return await _db.QueryAsync<BenchParentRow>(
            $"{BenchParentRow.Select} WHERE id = ANY({SqlArray.Of(_ids)}) ORDER BY id");
    }

    [Benchmark]
    [BenchmarkCategory("FindMany")]
    public async Task<List<BenchParentRow>> FindManyByKeys() {
        return await _db.FindManyAsync(BenchParentRow.ByKeys(_ids));
    }

    [Benchmark]
    [BenchmarkCategory("FindMany")]
    public async Task<List<BenchParentRow>> FindManyDeclared() {
        return await BenchParentQueries.OfIdsAsync(_db, _ids, CancellationToken.None);
    }

    [Benchmark(Baseline = true)]
    [BenchmarkCategory("FindManyTyped")]
    public async Task<List<BenchParentRow>> FindManyTypedHandWritten() {
        return await _db.QueryAsync<BenchParentRow>(
            $"{BenchParentRow.Select} WHERE id = ANY({SqlArray.Of(_typedIds)}) ORDER BY id");
    }

    [Benchmark]
    [BenchmarkCategory("FindManyTyped")]
    public async Task<List<BenchParentRow>> FindManyTypedDeclared() {
        return await BenchParentQueries.OfTypedIdsAsync(_db, _typedIds, CancellationToken.None);
    }

    [Benchmark(Baseline = true)]
    [BenchmarkCategory("FindManyLocked")]
    public async Task<List<BenchParentRow>> FindManyLockedHandWritten() {
        return await _locking.QueryAsync<BenchParentRow>(
            $"{BenchParentRow.Select} WHERE id = ANY({SqlArray.Of(_ids)}) ORDER BY id FOR NO KEY UPDATE");
    }

    [Benchmark]
    [BenchmarkCategory("FindManyLocked")]
    public async Task<List<BenchParentRow>> FindManyLockedByKeys() {
        return await _locking.FindManyAsync(BenchParentRow.ByKeys(_ids), RowLockMode.NoKeyUpdate);
    }

    [Benchmark(Baseline = true)]
    [BenchmarkCategory("FindChildren")]
    public async Task<int> FindChildrenHandWritten() {
        var children = await _db.QueryAsync<BenchChildRow>(
            $"{BenchChildRow.Select} WHERE parent_id = ANY({SqlArray.Of(_ids)}) ORDER BY id");
        var byParent = children.ToLookup(static child => child.ParentId);
        var count = 0;
        foreach (var parent in _parents)
            count += byParent[parent.Id].Count();
        return count;
    }

    [Benchmark]
    [BenchmarkCategory("FindChildren")]
    public async Task<int> FindChildrenByKeys() {
        var children = await _db.FindChildrenAsync(BenchChildRow.ForeignKeys.BenchParentRow, _parents);
        var count = 0;
        foreach (var parent in _parents)
            count += children.Of(parent).Count;
        return count;
    }
}

/// <summary>The parent row of the related-rows benchmarks.</summary>
[SqlRecord("related_parents")]
public sealed partial record BenchParentRow {
    [SqlKey] public required Guid Id { get; init; }

    public required string Name { get; init; }
}

/// <summary>The child row of the related-rows benchmarks: a key of its own and the key of its parent.</summary>
[SqlRecord("related_children")]
public sealed partial record BenchChildRow {
    [SqlKey] public required Guid Id { get; init; }

    [SqlForeignKey(typeof(BenchParentRow))] public required Guid ParentId { get; init; }

    public required string Name { get; init; }
}

/// <summary>A typed id of the parent row, bound as the <see cref="Guid"/> it wraps.</summary>
public readonly record struct BenchParentId(Guid Value) : ISqlConverter<BenchParentId, Guid> {
    public static Guid ToProvider(BenchParentId value) => value.Value;

    public static BenchParentId FromProvider(Guid value) => new(value);
}

/// <summary>The declared queries with an array parameter of the related-rows benchmarks (spec 0102).</summary>
public static partial class BenchParentQueries {
    private const string OfIds = "SELECT id, name FROM related_parents WHERE id = ANY(@ids) ORDER BY id";

    [SqlQuery(OfIds)]
    public static partial Task<List<BenchParentRow>> OfIdsAsync(ISqlStatementSession db, Guid[] ids, CancellationToken ct);

    [SqlQuery(OfIds)]
    public static partial Task<List<BenchParentRow>> OfTypedIdsAsync(ISqlStatementSession db, BenchParentId[] ids, CancellationToken ct);
}
