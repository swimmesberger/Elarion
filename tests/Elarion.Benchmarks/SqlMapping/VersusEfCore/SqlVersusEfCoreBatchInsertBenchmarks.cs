using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Engines;
using Elarion.EntityFrameworkCore.BulkOperations;
using Elarion.Sql;
using Microsoft.EntityFrameworkCore;

namespace Elarion.Benchmarks.SqlMapping.VersusEfCore;

// A batch of `Rows` new orders, each with a key the database assigns, into an empty table: one whole load per iteration
// (the table is truncated before each, outside the measurement). EF Core's change-tracked AddRange + SaveChanges is the
// baseline; Elarion's EF-tier binary COPY (ExecuteInsertAsync of Elarion.EntityFrameworkCore.BulkOperations) is EF's documented
// faster path and the extra column. The EF entities are built anew before each iteration, because SaveChanges writes the
// assigned keys back into them; the Elarion records are immutable and reused.
//
//   dotnet run --project tests/Elarion.Benchmarks -c Release -- --filter "*SqlVersusEfCoreBatchInsert*"
[MemoryDiagnoser]
[SimpleJob(RunStrategy.Monitoring, warmupCount: 1, iterationCount: 10, invocationCount: 1)]
[Config(typeof(SqlVersusEfCoreConfig))]
public class SqlVersusEfCoreBatchInsertBenchmarks {
    private SqlVersusEfCoreDatabase _database = null!;
    private ISqlDatabase _sql = null!;
    private IDbContextFactory<SqlVersusEfCoreContext> _ef = null!;
    private CmpOrder[] _rows = [];
    private EfOrder[] _entities = [];

    [Params(1_000, 100_000)] public int Rows { get; set; }

    [GlobalSetup]
    public void Setup() {
        _database = SqlVersusEfCoreDatabase.Start();
        _sql = _database.Sql;
        _ef = _database.Ef;

        var createdAt = new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);
        _rows = [
            .. Enumerable.Range(0, Rows).Select(i => new CmpOrder {
                CustomerId = SqlVersusEfCoreDatabase.CustomerId(i % SqlVersusEfCoreDatabase.Customers),
                ProductId = SqlVersusEfCoreDatabase.ProductId(i % SqlVersusEfCoreDatabase.Products),
                Status = (CmpOrderStatus)(i % 3),
                Quantity = 1 + i % 20,
                Total = 10.25m + i % 1000,
                Note = i % 3 == 0 ? null : "note of order " + i,
                CreatedAt = createdAt.AddSeconds(i)
            })
        ];
    }

    [IterationSetup]
    public void Reset() {
        // The checkpoint writes out what the previous load left in the write-ahead log, so that no load pays for another's.
        _database.Execute("TRUNCATE cmp_orders; CHECKPOINT;");
        _entities = [
            .. _rows.Select(row => new EfOrder {
                CustomerId = row.CustomerId,
                ProductId = row.ProductId,
                Status = row.Status,
                Quantity = row.Quantity,
                Total = row.Total,
                Note = row.Note,
                CreatedAt = row.CreatedAt
            })
        ];
    }

    [GlobalCleanup]
    public void Cleanup() {
        _database.Dispose();
    }

    [Benchmark(Baseline = true)]
    public async Task<int> EfCoreAddRangeSaveChanges() {
        await using var context = _ef.CreateDbContext();
        context.Orders.AddRange(_entities);
        return await context.SaveChangesAsync();
    }

    [Benchmark]
    public async Task<long> EfCoreElarionExecuteInsertAsync() {
        await using var context = _ef.CreateDbContext();
        return await context.Orders.ExecuteInsertAsync(_entities);
    }

    [Benchmark]
    public async Task<int> ElarionInsertManyAsync() {
        await using var db = await _sql.OpenSessionAsync();
        return await db.InsertManyAsync(_rows);
    }

    [Benchmark]
    public async Task<long> ElarionCopyInAsync() {
        await using var db = await _sql.OpenSessionAsync();
        return await db.CopyInAsync(_rows);
    }
}
