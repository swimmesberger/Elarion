using BenchmarkDotNet.Attributes;
using Elarion.Sql;
using Microsoft.EntityFrameworkCore;

namespace Elarion.Benchmarks.SqlMapping.VersusEfCore;

// Many rows into a list: every order of a table of `Rows` orders. EF Core reads without tracking. A compiled query is
// left out: it saves the query's translation, which is noise against materializing a thousand rows and more.
//
//   dotnet run --project tests/Elarion.Benchmarks -c Release -- --filter "*SqlVersusEfCoreRead*"
[MemoryDiagnoser]
[Config(typeof(SqlVersusEfCoreConfig))]
public class SqlVersusEfCoreReadBenchmarks {
    private SqlVersusEfCoreDatabase _database = null!;
    private ISqlDatabase _sql = null!;
    private IDbContextFactory<SqlVersusEfCoreContext> _ef = null!;

    [Params(1_000, 100_000)] public int Rows { get; set; }

    [GlobalSetup]
    public void Setup() {
        _database = SqlVersusEfCoreDatabase.Start();
        _database.SeedOrders(Rows);
        _sql = _database.Sql;
        _ef = _database.Ef;
    }

    [GlobalCleanup]
    public void Cleanup() {
        _database.Dispose();
    }

    [Benchmark(Baseline = true)]
    public async Task<List<EfOrder>> EfCoreToListNoTracking() {
        await using var context = _ef.CreateDbContext();
        return await context.Orders.AsNoTracking().ToListAsync();
    }

    [Benchmark]
    public async Task<List<CmpOrder>> ElarionQueryAsync() {
        await using var db = await _sql.OpenSessionAsync();
        return await db.QueryAsync<CmpOrder>($"{CmpOrder.Select}");
    }
}
