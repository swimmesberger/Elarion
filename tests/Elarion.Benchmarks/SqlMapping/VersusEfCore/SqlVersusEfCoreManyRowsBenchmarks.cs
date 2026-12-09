using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Configs;
using BenchmarkDotNet.Engines;
using Elarion.Abstractions;
using Elarion.Sql;
using Microsoft.EntityFrameworkCore;

namespace Elarion.Benchmarks.SqlMapping.VersusEfCore;

// Writes of 1,000 orders by key in a table of 10,000: the same change to every row (a set-based update), a change of
// its own to each row (loaded first, every version compared), and a delete. The table is seeded anew before each
// iteration, outside the measurement, so every iteration finds the same rows at the same versions; one iteration is one
// operation.
//
// EF Core's ExecuteUpdateAsync assigns one value, or one expression over the row's own columns, to every row it matches:
// it cannot give each row a value of its own in one statement. The per-row change is therefore written the way the EF
// Core docs teach a change: load tracked, change, SaveChangesAsync, which sends one UPDATE per row, batched.
//
//   dotnet run --project tests/Elarion.Benchmarks -c Release -- --filter "*SqlVersusEfCoreManyRows*"
[MemoryDiagnoser]
[SimpleJob(RunStrategy.Monitoring, warmupCount: 3, iterationCount: 30, invocationCount: 1)]
[GroupBenchmarksBy(BenchmarkLogicalGroupRule.ByCategory)]
[CategoriesColumn]
[Config(typeof(SqlVersusEfCoreConfig))]
public class SqlVersusEfCoreManyRowsBenchmarks {
    private const int Orders = 10_000;
    private const int Changed = 1_000;

    private SqlVersusEfCoreDatabase _database = null!;
    private ISqlDatabase _sql = null!;
    private IDbContextFactory<SqlVersusEfCoreContext> _ef = null!;
    private List<long> _ids = [];

    [GlobalSetup]
    public void Setup() {
        _database = SqlVersusEfCoreDatabase.Start();
        _sql = _database.Sql;
        _ef = _database.Ef;

        // Every tenth order: the rows are spread over the table, as the rows a person selects in a list are.
        _ids = [.. Enumerable.Range(1, Changed).Select(i => (long)i * (Orders / Changed))];
    }

    [IterationSetup]
    public void Reset() {
        _database.SeedOrders(Orders);
    }

    [GlobalCleanup]
    public void Cleanup() {
        _database.Dispose();
    }

    [Benchmark(Baseline = true)]
    [BenchmarkCategory("UpdateSameValue")]
    public async Task<int> EfCoreExecuteUpdateAsync() {
        var ids = _ids;
        await using var context = _ef.CreateDbContext();
        return await context.Orders.Where(order => ids.Contains(order.Id))
            .ExecuteUpdateAsync(set => set
                .SetProperty(order => order.Status, CmpOrderStatus.Shipped)
                .SetProperty(order => order.Version, order => order.Version + 1));
    }

    [Benchmark]
    [BenchmarkCategory("UpdateSameValue")]
    public async Task<int> ElarionUpdateManyAsync() {
        await using var db = await _sql.OpenSessionAsync();
        return await db.UpdateManyAsync(CmpOrder.ByKeys(_ids), CmpOrder.Set.Status(CmpOrderStatus.Shipped));
    }

    [Benchmark(Baseline = true)]
    [BenchmarkCategory("UpdateEachRow")]
    public async Task<int> EfCoreLoadChangeSaveChanges() {
        var ids = _ids;
        await using var context = _ef.CreateDbContext();
        var orders = await context.Orders.Where(order => ids.Contains(order.Id)).ToListAsync();
        foreach (var order in orders) {
            order.Quantity += order.Id % 2 == 0 ? 1 : 2;
            order.Version++;
        }

        return await context.SaveChangesAsync();
    }

    [Benchmark]
    [BenchmarkCategory("UpdateEachRow")]
    public async Task<Result<List<CmpOrder>>> ElarionFindManyUpdateManyAsync() {
        // One UPDATE … FROM unnest(…) for all rows, all at their version or none.
        await using var db = await _sql.OpenSessionAsync();
        var orders = await db.FindManyAsync(CmpOrder.ByKeys(_ids));
        var changed = new List<CmpOrder>(orders.Count);
        foreach (var order in orders) changed.Add(order with { Quantity = order.Quantity + (order.Id % 2 == 0 ? 1 : 2) });
        return await db.UpdateManyAsync(changed);
    }

    [Benchmark(Baseline = true)]
    [BenchmarkCategory("Delete")]
    public async Task<int> EfCoreExecuteDeleteAsync() {
        var ids = _ids;
        await using var context = _ef.CreateDbContext();
        return await context.Orders.Where(order => ids.Contains(order.Id)).ExecuteDeleteAsync();
    }

    [Benchmark]
    [BenchmarkCategory("Delete")]
    public async Task<int> ElarionDeleteManyAsync() {
        await using var db = await _sql.OpenSessionAsync();
        return await db.DeleteManyAsync(CmpOrder.ByKeys(_ids));
    }
}
