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
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static SqlSession Session() {
        return new SqlSession(new NoDatabase());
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
    public void TheStatement_IsTheQueryBetweenTheTexts() {
        var query = new SqlStatement($"SELECT sku FROM t WHERE a = {1} AND b = {"x"}");

        TextsOf<StockLevel>().Compose(query, SqlInsertFromTexts.Suffix).Text.Should().Be(
            "INSERT INTO stock_levels (sku, quantity, price_cents) SELECT src.sku, src.quantity, src.price_cents FROM (\n"
            + "SELECT sku FROM t WHERE a = @p0 AND b = @p1\n) AS src WHERE true");
        TextsOf<StockLevel>().Compose(query, StockLevelSqlMapper.UpsertFromSuffix).Text.Should().EndWith(
            "WHERE true ON CONFLICT (sku) DO UPDATE SET quantity = EXCLUDED.quantity, price_cents = EXCLUDED.price_cents");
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
