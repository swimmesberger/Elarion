using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Configs;
using Elarion.Abstractions;
using Elarion.Sql;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Elarion.Benchmarks.SqlMapping.VersusEfCore;

// The writes of one request, each its own unit of work: one insert with a key the database assigns, an update of one row
// under optimistic concurrency, and inserts that hit a unique constraint. Writes stay comparable without a reset: every
// insert gets a new key from the identity (the table grows by the appends of the run, which an append-only index does not
// notice), every update changes the same row to a new quantity, and a write that hits a constraint changes nothing.
//
//   dotnet run --project tests/Elarion.Benchmarks -c Release -- --filter "*SqlVersusEfCoreWrite*"
[MemoryDiagnoser]
[GroupBenchmarksBy(BenchmarkLogicalGroupRule.ByCategory)]
[CategoriesColumn]
[Config(typeof(SqlVersusEfCoreConfig))]
public class SqlVersusEfCoreWriteBenchmarks {
    private const int Orders = 10_000;

    private SqlVersusEfCoreDatabase _database = null!;
    private ISqlDatabase _sql = null!;
    private IDbContextFactory<SqlVersusEfCoreContext> _ef = null!;
    private Guid _customerId;
    private Guid _productId;
    private DateTimeOffset _createdAt;
    private long _orderId;
    private int _quantity;
    private Guid _existingCustomerId;
    private string _takenEmail = "";

    [GlobalSetup]
    public void Setup() {
        _database = SqlVersusEfCoreDatabase.Start();
        _database.SeedOrders(Orders);
        _sql = _database.Sql;
        _ef = _database.Ef;

        _customerId = SqlVersusEfCoreDatabase.CustomerId(7);
        _productId = SqlVersusEfCoreDatabase.ProductId(7);
        _createdAt = new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);
        _orderId = Orders / 2;
        _existingCustomerId = SqlVersusEfCoreDatabase.CustomerId(42);
        _takenEmail = "customer-43@example.com";
    }

    [GlobalCleanup]
    public void Cleanup() {
        _database.Dispose();
    }

    [Benchmark(Baseline = true)]
    [BenchmarkCategory("InsertOne")]
    public async Task<EfOrder> EfCoreAddSaveChanges() {
        await using var context = _ef.CreateDbContext();
        var order = new EfOrder {
            CustomerId = _customerId, ProductId = _productId, Status = CmpOrderStatus.Open, Quantity = 1, Total = 10.25m,
            Note = "a new order", CreatedAt = _createdAt
        };
        context.Orders.Add(order);
        await context.SaveChangesAsync();
        return order;
    }

    [Benchmark]
    [BenchmarkCategory("InsertOne")]
    public async Task<CmpOrder> ElarionInsertAsync() {
        await using var db = await _sql.OpenSessionAsync();
        return await db.InsertAsync(new CmpOrder {
            CustomerId = _customerId, ProductId = _productId, Status = CmpOrderStatus.Open, Quantity = 1, Total = 10.25m,
            Note = "a new order", CreatedAt = _createdAt
        });
    }

    [Benchmark(Baseline = true)]
    [BenchmarkCategory("UpdateOne")]
    public async Task<EfOrder> EfCoreLoadChangeSaveChanges() {
        // Load tracked, change, save: the UPDATE compares the version the row was read at and writes the next one.
        await using var context = _ef.CreateDbContext();
        var order = (await context.Orders.FindAsync(_orderId))!;
        order.Quantity = ++_quantity;
        order.Version++;
        await context.SaveChangesAsync();
        return order;
    }

    [Benchmark]
    [BenchmarkCategory("UpdateOne")]
    public async Task<Result<CmpOrder>> ElarionFindUpdateAsync() {
        // Load, change, save: the UPDATE compares the version the row was read at, and returns the row as stored.
        await using var db = await _sql.OpenSessionAsync();
        var order = await db.FindAsync(CmpOrder.ByKey(_orderId));
        return await db.UpdateAsync(order! with { Quantity = ++_quantity });
    }

    [Benchmark]
    [BenchmarkCategory("UpdateOne")]
    public async Task<int> EfCoreExecuteUpdateAsync() {
        // No load: one UPDATE that increments the version and compares none.
        var (id, quantity) = (_orderId, ++_quantity);
        await using var context = _ef.CreateDbContext();
        return await context.Orders.Where(order => order.Id == id)
            .ExecuteUpdateAsync(set => set
                .SetProperty(order => order.Quantity, quantity)
                .SetProperty(order => order.Version, order => order.Version + 1));
    }

    [Benchmark]
    [BenchmarkCategory("UpdateOne")]
    public async Task<bool> ElarionUpdateByKeySet() {
        // No load: one UPDATE that increments the version and compares none.
        await using var db = await _sql.OpenSessionAsync();
        return await db.UpdateAsync(CmpOrder.ByKey(_orderId), CmpOrder.Set.Quantity(++_quantity));
    }

    [Benchmark(Baseline = true)]
    [BenchmarkCategory("InsertOrGet")]
    public async Task<EfCustomer> EfCoreCatchUniqueViolationThenLoad() {
        // The key exists: the insert fails with 23505 on the primary key, and the handler loads the row that has it.
        var id = _existingCustomerId;
        await using var context = _ef.CreateDbContext();
        var customer = new EfCustomer { Id = id, Name = "Someone", Email = "someone@example.com" };
        context.Customers.Add(customer);
        try {
            await context.SaveChangesAsync();
            return customer;
        }
        catch (DbUpdateException exception) when (exception.InnerException is PostgresException {
                                                      SqlState: PostgresErrorCodes.UniqueViolation,
                                                      ConstraintName: "cmp_customers_pkey"
                                                  }) {
            return await context.Customers.AsNoTracking().FirstAsync(existing => existing.Id == id);
        }
    }

    [Benchmark]
    [BenchmarkCategory("InsertOrGet")]
    public async Task<Result<SqlInsertOrGet<CmpCustomer>, CmpEmailTaken>> ElarionInsertOrGetAsync() {
        // The key exists: INSERT … ON CONFLICT (id) DO NOTHING, then the find by key.
        await using var db = await _sql.OpenSessionAsync();
        return await db.InsertOrGetAsync(
            new CmpCustomer { Id = _existingCustomerId, Name = "Someone", Email = "someone@example.com" });
    }

    [Benchmark(Baseline = true)]
    [BenchmarkCategory("UniqueViolation")]
    public async Task<Result<EfCustomer, CmpEmailTaken>> EfCoreCatchDbUpdateException() {
        // The e-mail address is taken: the insert fails with 23505 on the unique constraint, which the handler answers.
        await using var context = _ef.CreateDbContext();
        var customer = new EfCustomer { Id = Guid.CreateVersion7(), Name = "Someone", Email = _takenEmail };
        context.Customers.Add(customer);
        try {
            await context.SaveChangesAsync();
            return customer;
        }
        catch (DbUpdateException exception) when (exception.InnerException is PostgresException {
                                                      SqlState: PostgresErrorCodes.UniqueViolation,
                                                      ConstraintName: "ux_cmp_customers_email"
                                                  }) {
            return new CmpEmailTaken(customer.Email);
        }
    }

    [Benchmark]
    [BenchmarkCategory("UniqueViolation")]
    public async Task<Result<CmpCustomer, CmpEmailTaken>> ElarionSqlUniqueDeclaredError() {
        // The e-mail address is taken: [SqlUnique] maps the violation to the declared error, built from the row.
        await using var db = await _sql.OpenSessionAsync();
        return await db.InsertAsync(new CmpCustomer { Id = Guid.CreateVersion7(), Name = "Someone", Email = _takenEmail });
    }
}
