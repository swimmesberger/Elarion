using System.Data.Common;
using AwesomeAssertions;
using Elarion.Abstractions.MultiTenancy;
using Elarion.MultiTenancy;
using Elarion.Sql;
using Xunit;

namespace Elarion.Tests.SqlMapping;

/// <summary>
/// What spec 0091 refuses or answers before a connection is asked for, on a session that has none to give, and the text
/// an insert from a query runs, which <c>SqlDescribedStatementsGeneratorTests</c> holds the build to.
/// </summary>
public sealed class SqlInsertFromCallTests {
    private static readonly string TenantId = Guid.CreateVersion7().ToString();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static SqlSession Session(ITenantContext? tenant = null) {
        return new SqlSession(new NoDatabase(), tenant: tenant);
    }

    [Fact]
    public async Task AnEmptyQuery_IsRefused() {
        await using var session = Session();

        foreach (var call in new Func<Task>[] {
                     () => session.InsertFromAsync<StockLevel>(SqlStatement.Empty, Ct),
                     () => session.InsertMissingFromAsync<StockLevel>($" ", Ct),
                     () => session.UpsertFromAsync<StockLevel>($"\n", Ct),
                     () => session.InsertFromReturningAsync<StockLevel>(SqlStatement.Empty, Ct)
                 })
            await call.Should().ThrowAsync<ArgumentException>();
    }

    [Fact]
    public async Task ATenantScopedRecord_WithoutACurrentTenant_IsRefused() {
        await using var none = Session(new TenantContext(new NoTenantResolver()));
        var system = new TenantContext(new NoTenantResolver());
        using var entered = system.SystemScope();
        await using var across = Session(system);

        var unscoped = () => none.InsertFromAsync<TenantStockLevel>($"SELECT 1 AS sku", Ct);
        await unscoped.Should().ThrowAsync<TenantScopeViolationException>();
        var inSystem = () => across.UpsertFromAsync<TenantStockLevel>($"SELECT 1 AS sku", Ct);
        (await inSystem.Should().ThrowAsync<TenantScopeViolationException>()).WithMessage("*ITenantContext.Scope(id)*");
    }

    [Fact]
    public async Task AStreamWithoutARow_IsReadToItsEnd_AndSendsNothing() {
        await using var session = Session();
        var disposed = false;

        (await session.CopyInAsync(Empty(), Ct)).Should().Be(0);

        disposed.Should().BeTrue();

        async IAsyncEnumerable<StockLevel> Empty() {
            try {
                await Task.Yield();
                yield break;
            }
            finally {
                disposed = true;
            }
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public async Task ABatchSizeBelowOne_IsRefused(int batchSize) {
        await using var session = Session();

        var read = () => EnumerateAsync(session, batchSize);

        await read.Should().ThrowAsync<ArgumentOutOfRangeException>();
    }

    [Fact]
    public async Task AReadInBatches_WithoutATransaction_IsRefused_AndSaysWhatToDo() {
        await using var session = Session();

        var read = () => EnumerateAsync(session, SqlBatches.DefaultSize);

        (await read.Should().ThrowAsync<InvalidOperationException>()).WithMessage("*unit of work*QueryUnbufferedAsync*");
    }

    [Fact]
    public void TheStatement_IsTheQueryBetweenTheTexts_WithTheTenantAsTheFirstParameter() {
        var query = new SqlStatement($"SELECT sku FROM t WHERE a = {1} AND b = {"x"}");

        TextsOf<StockLevel>().Compose(query, null, SqlInsertFromTexts.Suffix).Text.Should().Be(
            "INSERT INTO stock_levels (sku, quantity, price_cents) SELECT src.sku, src.quantity, src.price_cents FROM (\n"
            + "SELECT sku FROM t WHERE a = @p0 AND b = @p1\n) AS src WHERE true");
        TextsOf<TenantStockLevel>().Compose(query, Guid.Parse(TenantId), TenantStockLevelSqlMapper.UpsertFromSuffix).Text
            .Should().Be(
                "INSERT INTO tenant_stock_levels (sku, tenant_id, quantity) SELECT src.sku, @p0, src.quantity FROM (\n"
                + "SELECT sku FROM t WHERE a = @p1 AND b = @p2\n) AS src WHERE true ON CONFLICT (sku) DO UPDATE SET "
                + "quantity = EXCLUDED.quantity WHERE tenant_stock_levels.tenant_id = EXCLUDED.tenant_id");
        StockCountSqlMapper.InsertFromSuffix.Should().Be(SqlInsertFromTexts.Suffix);
    }

    private static SqlInsertFromTexts TextsOf<T>() where T : ISqlRecord<T> => T.InsertFromTexts;

    private static async Task EnumerateAsync(ISqlSession session, int batchSize) {
        await foreach (var _ in session.QueryBatchesAsync<StockLevel>(StockLevel.Select, batchSize, Ct)) { }
    }

    private sealed class NoDatabase : ISqlDatabase {
        public DbDataSource GetDataSource() => throw new InvalidOperationException("No connection may be asked for.");
    }

    private sealed class NoTenantResolver : ITenantResolver {
        public string? Resolve() => null;
    }
}
