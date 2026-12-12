using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Configs;
using Elarion.Abstractions;
using Elarion.Abstractions.Coordination;
using Elarion.Sql;
using Npgsql;
using Testcontainers.PostgreSql;

namespace Elarion.Benchmarks.SqlMapping;

// The key statements of spec 0010 against the hand-written statement each replaces, on real PostgreSQL
// (Testcontainers; requires a Docker-compatible runtime). The gate (ADR-0058, plan 0010): the generated call
// allocates no more than the hand-written one on the same session surface, and is within noise in time. The locked
// find of spec 0024 runs on a second connection in a transaction held for the whole run, so the lock is re-taken on a
// row of its own that the transaction already holds, and the other categories run outside it. The declared queries of
// spec 0043 run in the Find and PartialUpdate categories, beside the provider command a developer writes by hand with
// the parameter bound by position (SC-001: the declared query allocates no more than it). The Search category is
// spec 0044: a search with two optional filters, one set, as query variants, as one text, and composed with SqlWhere,
// against the same query declared without optional filters (SC-003: the variants allocate no more than it).
//
//   dotnet run --project tests/Elarion.Benchmarks -c Release -- --filter "*SqlKeyStatement*"
[MemoryDiagnoser]
[SimpleJob(warmupCount: 3, iterationCount: 10)]
[GroupBenchmarksBy(BenchmarkLogicalGroupRule.ByCategory)]
[CategoriesColumn]
public class PostgreSqlSqlKeyStatementBenchmarks {
    private PostgreSqlContainer _container = null!;
    private NpgsqlConnection _connection = null!;
    private ISqlSession _db = null!;
    private NpgsqlConnection _lockingConnection = null!;
    private NpgsqlTransaction _lockingTransaction = null!;
    private ISqlSession _locking = null!;
    private Guid _id;
    private Guid _missingId;
    private Guid _lockedId;
    private BenchKeyRow _handWrittenRow = null!;
    private BenchKeyRow _generatedRow = null!;
    private int _quantity;

    [GlobalSetup]
    public void Setup() {
        _container = new PostgreSqlBuilder("postgres:17-alpine").Build();
        _container.StartAsync().GetAwaiter().GetResult();

        _connection = new NpgsqlConnection(_container.GetConnectionString());
        _connection.Open();
        _db = _connection.AsSqlSession();
        using (var create = new NpgsqlCommand(
                   """
                   CREATE TABLE key_rows (
                       id uuid PRIMARY KEY,
                       name text NOT NULL,
                       quantity int NOT NULL,
                       version int NOT NULL
                   );
                   """, _connection)) {
            create.ExecuteNonQuery();
        }

        _id = Guid.CreateVersion7();
        _missingId = Guid.CreateVersion7();
        _generatedRow = _db.InsertAsync(new BenchKeyRow { Id = _id, Name = "row", Quantity = 1 }).GetAwaiter()
            .GetResult();
        _handWrittenRow = _generatedRow;

        _lockedId = Guid.CreateVersion7();
        _db.InsertAsync(new BenchKeyRow { Id = _lockedId, Name = "locked", Quantity = 1 }).GetAwaiter().GetResult();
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
        _container.DisposeAsync().AsTask().GetAwaiter().GetResult();
    }

    [Benchmark(Baseline = true)]
    [BenchmarkCategory("Find")]
    public async Task<BenchKeyRow?> FindHandWritten() {
        return await _db.QueryFirstOrDefaultAsync<BenchKeyRow>($"{BenchKeyRow.Select} WHERE id = {_id}");
    }

    [Benchmark]
    [BenchmarkCategory("Find")]
    public async Task<BenchKeyRow?> FindByKey() {
        return await _db.FindAsync(BenchKeyRow.ByKey(_id));
    }

    [Benchmark]
    [BenchmarkCategory("Find")]
    public async Task<BenchKeyRow?> FindDeclared() {
        return await BenchKeyQueries.FindAsync(_db, _id, CancellationToken.None);
    }

    [Benchmark(Baseline = true)]
    [BenchmarkCategory("Search")]
    public async Task<List<BenchKeyRow>> SearchWithoutOptionalFilters() {
        return await BenchKeyQueries.NamedAsync(_db, "row", CancellationToken.None);
    }

    [Benchmark]
    [BenchmarkCategory("Search")]
    public async Task<List<BenchKeyRow>> SearchVariants() {
        return await BenchKeyQueries.SearchAsync(_db, "row", null, CancellationToken.None);
    }

    [Benchmark]
    [BenchmarkCategory("Search")]
    public async Task<List<BenchKeyRow>> SearchAsOneText() {
        return await BenchKeyQueries.SearchAsWrittenAsync(_db, "row", null, CancellationToken.None);
    }

    [Benchmark]
    [BenchmarkCategory("Search")]
    public async Task<List<BenchKeyRow>> SearchComposed() {
        string? name = "row";
        int? minQuantity = null;
        var where = new SqlWhere();
        if (name is not null) where.And($"name = {name}");
        if (minQuantity is not null) where.And($"quantity >= {minQuantity}");
        return await _db.QueryAsync<BenchKeyRow>($"{BenchKeyRow.Select} {where}");
    }

    [Benchmark]
    [BenchmarkCategory("Find")]
    public async Task<BenchKeyRow?> FindProviderCommand() {
        // What a developer writes on the provider alone: the text with $1, the parameter unnamed, the record's mapper.
        await using var command = new NpgsqlCommand("SELECT id, name, quantity, version FROM key_rows WHERE id = $1", _connection);
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = _id });
        await using var reader = await command.ExecuteReaderAsync();
        return await reader.ReadAsync() ? BenchKeyRow.SqlMapper.Read(reader) : null;
    }

    [Benchmark(Baseline = true)]
    [BenchmarkCategory("FindLocked")]
    public async Task<BenchKeyRow?> FindLockedHandWritten() {
        return await _locking.QueryFirstOrDefaultAsync<BenchKeyRow>(
            $"{BenchKeyRow.Select} WHERE id = {_lockedId} FOR NO KEY UPDATE");
    }

    [Benchmark]
    [BenchmarkCategory("FindLocked")]
    public async Task<BenchKeyRow?> FindLockedByKey() {
        return await _locking.FindAsync(BenchKeyRow.ByKey(_lockedId), RowLockMode.NoKeyUpdate);
    }

    [Benchmark(Baseline = true)]
    [BenchmarkCategory("Update")]
    public async Task<BenchKeyRow?> UpdateHandWritten() {
        // The statement a handler writes to keep the version true and get the stored row back.
        var row = _handWrittenRow;
        var stored = await _db.QueryFirstOrDefaultAsync<BenchKeyRow>(
            $"""
             UPDATE key_rows SET name = {row.Name}, quantity = {row.Quantity}, version = version + 1
             WHERE id = {row.Id} AND version = {row.Version}
             RETURNING id, name, quantity, version
             """);
        _handWrittenRow = stored!;
        _generatedRow = stored!;
        return stored;
    }

    [Benchmark]
    [BenchmarkCategory("Update")]
    public async Task<Result<BenchKeyRow>> UpdateRow() {
        var result = await _db.UpdateAsync(_generatedRow);
        _generatedRow = result.Value;
        _handWrittenRow = result.Value;
        return result;
    }

    [Benchmark(Baseline = true)]
    [BenchmarkCategory("PartialUpdate")]
    public async Task<int> PartialUpdateHandWritten() {
        return await _db.ExecuteAsync(
            $"UPDATE key_rows SET quantity = {++_quantity}, version = version + 1 WHERE id = {_id}");
    }

    [Benchmark]
    [BenchmarkCategory("PartialUpdate")]
    public async Task<bool> PartialUpdateByKey() {
        return await _db.UpdateAsync(BenchKeyRow.ByKey(_id), BenchKeyRow.Set.Quantity(++_quantity));
    }

    [Benchmark]
    [BenchmarkCategory("PartialUpdate")]
    public async Task<int> PartialUpdateDeclared() {
        return await BenchKeyQueries.SetQuantityAsync(_db, _id, ++_quantity, CancellationToken.None);
    }

    [Benchmark]
    [BenchmarkCategory("PartialUpdate")]
    public async Task<int> PartialUpdateProviderCommand() {
        await using var command = new NpgsqlCommand(
            "UPDATE key_rows SET quantity = $1, version = version + 1 WHERE id = $2", _connection);
        command.Parameters.Add(new NpgsqlParameter<int> { TypedValue = ++_quantity });
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = _id });
        return await command.ExecuteNonQueryAsync();
    }

    [Benchmark(Baseline = true)]
    [BenchmarkCategory("Delete")]
    public async Task<int> DeleteHandWritten() {
        // A key no row has: the statement runs and deletes nothing, so every iteration measures the same work.
        return await _db.ExecuteAsync($"DELETE FROM key_rows WHERE id = {_missingId}");
    }

    [Benchmark]
    [BenchmarkCategory("Delete")]
    public async Task<bool> DeleteByKey() {
        return await _db.DeleteAsync(BenchKeyRow.ByKey(_missingId));
    }
}

/// <summary>The row of the key statement benchmarks: a key and a numeric version.</summary>
[SqlRecord("key_rows")]
public sealed partial record BenchKeyRow {
    [SqlKey] public required Guid Id { get; init; }

    public required string Name { get; init; }

    public int Quantity { get; init; }

    [SqlVersion] public int Version { get; init; }
}

/// <summary>The declared queries of the key statement benchmarks (spec 0043).</summary>
public static partial class BenchKeyQueries {
    [SqlQuery("SELECT id, name, quantity, version FROM key_rows WHERE id = @id")]
    public static partial Task<BenchKeyRow?> FindAsync(ISqlStatementSession db, Guid id, CancellationToken ct);

    [SqlQuery("UPDATE key_rows SET quantity = @quantity, version = version + 1 WHERE id = @id")]
    public static partial Task<int> SetQuantityAsync(ISqlStatementSession db, Guid id, int quantity, CancellationToken ct);

    // The search of spec 0044: two optional filters, and the same query without them.
    private const string Search = """
        SELECT id, name, quantity, version FROM key_rows
        WHERE (@name IS NULL OR name = @name) AND (@minQuantity IS NULL OR quantity >= @minQuantity)
        """;

    [SqlQuery("SELECT id, name, quantity, version FROM key_rows WHERE name = @name")]
    public static partial Task<List<BenchKeyRow>> NamedAsync(ISqlStatementSession db, string name, CancellationToken ct);

    [SqlQuery(Search)]
    public static partial Task<List<BenchKeyRow>> SearchAsync(ISqlStatementSession db, string? name, int? minQuantity, CancellationToken ct);

    [SqlQuery(Search, FoldOptionalFilters = false)]
    public static partial Task<List<BenchKeyRow>> SearchAsWrittenAsync(ISqlStatementSession db, string? name, int? minQuantity, CancellationToken ct);
}
