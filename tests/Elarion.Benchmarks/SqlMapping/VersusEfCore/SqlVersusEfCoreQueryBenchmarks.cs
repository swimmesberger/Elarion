using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Configs;
using Elarion.Abstractions.Paging;
using Elarion.Paging;
using Elarion.Sql;
using Microsoft.EntityFrameworkCore;

namespace Elarion.Benchmarks.SqlMapping.VersusEfCore;

// The reads of one request over 100,000 orders of 1,000 customers: one row by key, a join of three tables into a
// projection (the 100 orders of one customer with their customer's and product's names), and a keyset page of 50 in the
// middle of the table, newest first. EF Core's compiled query (EF.CompileAsyncQuery) is the extra column where it is
// EF's documented faster idiom.
//
//   dotnet run --project tests/Elarion.Benchmarks -c Release -- --filter "*SqlVersusEfCoreQuery*"
[MemoryDiagnoser]
[GroupBenchmarksBy(BenchmarkLogicalGroupRule.ByCategory)]
[CategoriesColumn]
[Config(typeof(SqlVersusEfCoreConfig))]
public class SqlVersusEfCoreQueryBenchmarks {
    private const int Orders = 100_000;
    private const int PageSize = 50;

    private static readonly SqlSortMap<CmpOrder> Sort = SqlSortMap<CmpOrder>
        .CreateBuilder("createdAt", CmpOrder.SortBy.CreatedAt, SortDirection.Descending)
        .ThenBy(CmpOrder.SortBy.Id, SortDirection.Descending)
        .Build();

    private static readonly Func<SqlVersusEfCoreContext, long, Task<EfOrder?>> OrderById =
        EF.CompileAsyncQuery((SqlVersusEfCoreContext context, long id) =>
            context.Orders.AsNoTracking().FirstOrDefault(order => order.Id == id));

    private static readonly Func<SqlVersusEfCoreContext, Guid, IAsyncEnumerable<CmpOrderSummary>> SummariesOf =
        EF.CompileAsyncQuery((SqlVersusEfCoreContext context, Guid customer) =>
            context.Orders
                .Where(order => order.CustomerId == customer)
                .OrderBy(order => order.Id)
                .Select(order => new CmpOrderSummary {
                    Id = order.Id,
                    CreatedAt = order.CreatedAt,
                    Total = order.Total,
                    CustomerName = order.Customer!.Name,
                    ProductName = order.Product!.Name
                }));

    private static readonly Func<SqlVersusEfCoreContext, DateTimeOffset, long, IAsyncEnumerable<EfOrder>> PageAfter =
        EF.CompileAsyncQuery((SqlVersusEfCoreContext context, DateTimeOffset createdAt, long id) =>
            context.Orders.AsNoTracking()
                .Where(order => EF.Functions.LessThan(
                    ValueTuple.Create(order.CreatedAt, order.Id), ValueTuple.Create(createdAt, id)))
                .OrderByDescending(order => order.CreatedAt).ThenByDescending(order => order.Id)
                .Take(PageSize + 1));

    private SqlVersusEfCoreDatabase _database = null!;
    private ISqlDatabase _sql = null!;
    private IDbContextFactory<SqlVersusEfCoreContext> _ef = null!;
    private long _orderId;
    private Guid _customerId;
    private KeysetPageRequest _pageRequest = null!;
    private DateTimeOffset _afterCreatedAt;
    private long _afterId;

    [GlobalSetup]
    public void Setup() {
        _database = SqlVersusEfCoreDatabase.Start();
        _database.SeedOrders(Orders);
        _sql = _database.Sql;
        _ef = _database.Ef;

        _orderId = Orders / 2;
        _customerId = SqlVersusEfCoreDatabase.CustomerId(500);

        // The page after the middle order, newest first: Elarion seeks past the cursor of that order, EF Core past its
        // sort values. A cursor names the record and its sort, not the statement, so the first page of the orders up
        // to the middle one ends with the cursor of the middle one.
        _afterId = Orders / 2;
        _afterCreatedAt = SqlVersusEfCoreDatabase.OrderCreatedAt(_afterId);
        _pageRequest = new KeysetPageRequest { After = CursorOfMiddleAsync().GetAwaiter().GetResult(), Size = PageSize };
    }

    private async Task<string?> CursorOfMiddleAsync() {
        await using var db = await _sql.OpenSessionAsync();
        var upToTheMiddle = await db.QueryKeysetPageAsync<CmpOrder>(
            $"{CmpOrder.Select} WHERE id <= {_afterId}", new KeysetPageRequest { Size = 1 }, Sort);
        if (upToTheMiddle.Items[0].Id != _afterId || upToTheMiddle.Items[0].CreatedAt != _afterCreatedAt)
            throw new InvalidOperationException("The seed did not write the orders in the order of their creation time.");

        return upToTheMiddle.EndCursor;
    }

    [GlobalCleanup]
    public void Cleanup() {
        _database.Dispose();
    }

    [Benchmark(Baseline = true)]
    [BenchmarkCategory("ByKey")]
    public async Task<EfOrder?> EfCoreFirstOrDefaultNoTracking() {
        var id = _orderId;
        await using var context = _ef.CreateDbContext();
        return await context.Orders.AsNoTracking().FirstOrDefaultAsync(order => order.Id == id);
    }

    [Benchmark]
    [BenchmarkCategory("ByKey")]
    public async Task<EfOrder?> EfCoreFindAsyncTracked() {
        // DbSet.FindAsync is EF Core's call by key; it always tracks what it loads.
        await using var context = _ef.CreateDbContext();
        return await context.Orders.FindAsync(_orderId);
    }

    [Benchmark]
    [BenchmarkCategory("ByKey")]
    public async Task<EfOrder?> EfCoreCompiledQuery() {
        await using var context = _ef.CreateDbContext();
        return await OrderById(context, _orderId);
    }

    [Benchmark]
    [BenchmarkCategory("ByKey")]
    public async Task<CmpOrder?> ElarionFindAsync() {
        await using var db = await _sql.OpenSessionAsync();
        return await db.FindAsync(CmpOrder.ByKey(_orderId));
    }

    [Benchmark(Baseline = true)]
    [BenchmarkCategory("Join")]
    public async Task<List<CmpOrderSummary>> EfCoreSelectProjection() {
        var customer = _customerId;
        await using var context = _ef.CreateDbContext();
        return await context.Orders
            .Where(order => order.CustomerId == customer)
            .OrderBy(order => order.Id)
            .Select(order => new CmpOrderSummary {
                Id = order.Id,
                CreatedAt = order.CreatedAt,
                Total = order.Total,
                CustomerName = order.Customer!.Name,
                ProductName = order.Product!.Name
            })
            .ToListAsync();
    }

    [Benchmark]
    [BenchmarkCategory("Join")]
    public async Task<List<CmpOrderSummary>> EfCoreCompiledQueryProjection() {
        await using var context = _ef.CreateDbContext();
        var summaries = new List<CmpOrderSummary>();
        await foreach (var summary in SummariesOf(context, _customerId)) summaries.Add(summary);
        return summaries;
    }

    [Benchmark]
    [BenchmarkCategory("Join")]
    public async Task<List<CmpOrderSummary>> ElarionRowRecordFromStatement() {
        await using var db = await _sql.OpenSessionAsync();
        return await db.QueryAsync<CmpOrderSummary>(CmpOrderSummary.Query(_customerId));
    }

    [Benchmark(Baseline = true)]
    [BenchmarkCategory("KeysetPage")]
    public async Task<(List<EfOrder> Items, bool HasNext)> EfCoreWhereOrderByTake() {
        // Npgsql's row-value comparison, (created_at, id) < (@p0, @p1): the seek an index on the sort serves, the same
        // predicate the Elarion page sends. One row past the page says whether there is a next one.
        var (createdAt, id) = (_afterCreatedAt, _afterId);
        await using var context = _ef.CreateDbContext();
        var items = await context.Orders.AsNoTracking()
            .Where(order => EF.Functions.LessThan(
                ValueTuple.Create(order.CreatedAt, order.Id), ValueTuple.Create(createdAt, id)))
            .OrderByDescending(order => order.CreatedAt).ThenByDescending(order => order.Id)
            .Take(PageSize + 1)
            .ToListAsync();
        var hasNext = items.Count > PageSize;
        if (hasNext) items.RemoveAt(PageSize);
        return (items, hasNext);
    }

    [Benchmark]
    [BenchmarkCategory("KeysetPage")]
    public async Task<(List<EfOrder> Items, bool HasNext)> EfCoreCompiledQueryPage() {
        await using var context = _ef.CreateDbContext();
        var items = new List<EfOrder>(PageSize + 1);
        await foreach (var order in PageAfter(context, _afterCreatedAt, _afterId)) items.Add(order);
        var hasNext = items.Count > PageSize;
        if (hasNext) items.RemoveAt(PageSize);
        return (items, hasNext);
    }

    [Benchmark]
    [BenchmarkCategory("KeysetPage")]
    public async Task<Page<CmpOrder>> ElarionQueryKeysetPageAsync() {
        // Decodes the request's cursor, and encodes the page's start and end cursors, which the EF Core columns leave to
        // the handler.
        await using var db = await _sql.OpenSessionAsync();
        return await db.QueryKeysetPageAsync<CmpOrder>($"{CmpOrder.Select}", _pageRequest, Sort);
    }
}
