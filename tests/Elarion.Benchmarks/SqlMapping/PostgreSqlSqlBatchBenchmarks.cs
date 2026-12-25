using BenchmarkDotNet.Attributes;
using Elarion.Sql;
using Elarion.Sql.PostgreSql;
using Npgsql;
using Testcontainers.PostgreSql;

namespace Elarion.Benchmarks.SqlMapping;

// A statement batch against the same statements one by one, against real PostgreSQL (Testcontainers; requires a
// Docker-compatible runtime), gating spec 0103: three unrelated reads wait once (SC-001), three writes that commit
// together take less than two thirds of the time (SC-002). The batch written by hand on NpgsqlBatch says what the
// tier's own part costs.
//
//   dotnet run --project tests/Elarion.Benchmarks -c Release -- --filter "*SqlBatch*"
[MemoryDiagnoser]
[SimpleJob(warmupCount: 3, iterationCount: 10)]
[GroupBenchmarksBy(BenchmarkDotNet.Configs.BenchmarkLogicalGroupRule.ByCategory)]
[CategoriesColumn]
public partial class PostgreSqlSqlBatchBenchmarks {
    private PostgreSqlContainer _container = null!;
    private NpgsqlConnection _connection = null!;
    private ISqlSession _db = null!;
    private readonly int _id = 7;

    [GlobalSetup]
    public void Setup() {
        _container = new PostgreSqlBuilder("postgres:17-alpine").Build();
        _container.StartAsync().GetAwaiter().GetResult();
        // As AddElarionPostgreSql sets it.
        _connection = new NpgsqlConnection(_container.GetConnectionString() + ";Max Auto Prepare=64");
        _connection.Open();
        _db = _connection.AsSqlSession(batchDriver: PostgreSqlBatchDriver.Instance);
        using var command = new NpgsqlCommand(
            "CREATE TABLE batch_rows (id int PRIMARY KEY, quantity int NOT NULL); "
            + "INSERT INTO batch_rows SELECT i, i % 100 FROM generate_series(1, 1000) AS i;", _connection);
        command.ExecuteNonQuery();
    }

    [GlobalCleanup]
    public void Cleanup() {
        _connection.Dispose();
        _container.DisposeAsync().AsTask().GetAwaiter().GetResult();
    }

    [Benchmark(Baseline = true), BenchmarkCategory("Reads")]
    public async Task<int> ThreeReads_OneByOne() {
        var first = await _db.QueryValueAsync<int>($"SELECT quantity FROM batch_rows WHERE id = {_id}");
        var second = await _db.QueryValueAsync<int>($"SELECT id FROM batch_rows WHERE id = {_id}");
        var third = await _db.QueryValueAsync<int>($"SELECT quantity + 1 FROM batch_rows WHERE id = {_id}");
        return first + second + third;
    }

    [Benchmark, BenchmarkCategory("Reads")]
    public async Task<int> ThreeReads_Batch() {
        var batch = _db.CreateBatch();
        var first = batch.QueryValue<int>($"SELECT quantity FROM batch_rows WHERE id = {_id}");
        var second = batch.QueryValue<int>($"SELECT id FROM batch_rows WHERE id = {_id}");
        var third = batch.QueryValue<int>($"SELECT quantity + 1 FROM batch_rows WHERE id = {_id}");
        await batch.RunAsync();
        return first.Value + second.Value + third.Value;
    }

    [Benchmark, BenchmarkCategory("Reads")]
    public async Task<int> ThreeReads_BatchOfDeclaredQueries() {
        var batch = _db.CreateBatch();
        var first = batch.Add(Quantity(_id));
        var second = batch.Add(Id(_id));
        var third = batch.Add(QuantityPlusOne(_id));
        await batch.RunAsync();
        return first.Value + second.Value + third.Value;
    }

    [SqlQuery("SELECT quantity FROM batch_rows WHERE id = @id")]
    private static partial SqlQuery<int> Quantity(int id);

    [SqlQuery("SELECT id FROM batch_rows WHERE id = @id")]
    private static partial SqlQuery<int> Id(int id);

    [SqlQuery("SELECT quantity + 1 FROM batch_rows WHERE id = @id")]
    private static partial SqlQuery<int> QuantityPlusOne(int id);

    [Benchmark, BenchmarkCategory("Reads")]
    public async Task<int> ThreeReads_NpgsqlBatchByHand() {
        await using var batch = new NpgsqlBatch(_connection);
        Add(batch, "SELECT quantity FROM batch_rows WHERE id = $1", _id);
        Add(batch, "SELECT id FROM batch_rows WHERE id = $1", _id);
        Add(batch, "SELECT quantity + 1 FROM batch_rows WHERE id = $1", _id);
        await using var reader = await batch.ExecuteReaderAsync();
        var sum = 0;
        do {
            await reader.ReadAsync();
            sum += reader.GetInt32(0);
        } while (await reader.NextResultAsync());

        return sum;
    }

    [Benchmark(Baseline = true), BenchmarkCategory("Writes")]
    public async Task<int> ThreeWrites_InATransaction_OneByOne() {
        await using var transaction = await _connection.BeginTransactionAsync();
        var db = _connection.AsSqlSession(transaction, batchDriver: PostgreSqlBatchDriver.Instance);
        var changed = await db.ExecuteAsync($"UPDATE batch_rows SET quantity = quantity + 1 WHERE id = {_id}");
        changed += await db.ExecuteAsync($"UPDATE batch_rows SET quantity = quantity - 1 WHERE id = {_id + 1}");
        changed += await db.ExecuteAsync($"UPDATE batch_rows SET quantity = {_id} WHERE id = {_id + 2}");
        await transaction.CommitAsync();
        return changed;
    }

    [Benchmark, BenchmarkCategory("Writes")]
    public async Task<int> ThreeWrites_Batch() {
        var batch = _db.CreateBatch();
        var first = batch.Execute($"UPDATE batch_rows SET quantity = quantity + 1 WHERE id = {_id}");
        var second = batch.Execute($"UPDATE batch_rows SET quantity = quantity - 1 WHERE id = {_id + 1}");
        var third = batch.Execute($"UPDATE batch_rows SET quantity = {_id} WHERE id = {_id + 2}");
        await batch.RunAsync();
        return first.Value + second.Value + third.Value;
    }

    private static void Add(NpgsqlBatch batch, string text, int id) {
        batch.BatchCommands.Add(new NpgsqlBatchCommand(text) { Parameters = { new NpgsqlParameter<int> { TypedValue = id } } });
    }
}
