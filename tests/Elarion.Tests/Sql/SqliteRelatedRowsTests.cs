using AwesomeAssertions;
using Elarion.Abstractions.Coordination;
using Elarion.Abstractions.Pipeline;
using Elarion.Sql;
using Elarion.Sql.Sqlite;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Elarion.Tests.SqlMapping;

/// <summary>
/// Spec 0030 on SQLite (a database file per test): the shared scenarios, and the expanded list and the write transaction
/// that stand in for PostgreSQL's array parameter and row locks.
/// </summary>
public sealed class SqliteRelatedRowsTests : SqlRelatedRowsTests, IDisposable {
    private readonly string _path = Path.Combine(
        Path.GetTempPath(), "elarion_sqlite_related_" + Guid.CreateVersion7().ToString("N") + ".db");

    public SqliteRelatedRowsTests() {
        SqliteKeyStatementsTests.CreateSchema(ConnectionString(30));
    }

    protected override bool IsAvailable => true;

    protected override string SkipReason => "";

    private protected override SqlSession NewSession() {
        return NewSession(30);
    }

    [Fact]
    public async Task FindManyLocked_OnSqlite_KeepsEveryOtherWriterOutUntilTheTransactionEnds() {
        var orders = await StoreOrdersAsync(2);
        await using var holder = NewSession();
        IUnitOfWork holding = holder;
        var held = await holding.BeginAsync(UnitOfWorkOptions.Default, Ct);
        (await holder.FindManyAsync(KeyOrder.ByKeys(orders.Select(static order => order.Id)), RowLockMode.Update, Ct))
            .Should().HaveCount(2);

        // One second is the shortest wait Microsoft.Data.Sqlite allows before it reports a busy database.
        var write = async () => {
            await using var contender = NewSession(1);
            IUnitOfWork contending = contender;
            await using var scope = await contending.BeginAsync(UnitOfWorkOptions.Default, Ct);
            await contender.UpdateAsync(KeyOrder.ByKey(orders[0].Id), [KeyOrder.Set.Customer("Contender")], Ct);
        };
        (await write.Should().ThrowAsync<SqliteException>()).Which.SqliteErrorCode.Should().Be(5, "SQLITE_BUSY");

        await held.CommitAsync(Ct);
        await held.DisposeAsync();
    }

    public void Dispose() {
        SqliteConnection.ClearAllPools();
        foreach (var suffix in new[] { "", "-journal", "-wal", "-shm" })
            if (File.Exists(_path + suffix))
                File.Delete(_path + suffix);
    }

    private string ConnectionString(int timeoutSeconds) {
        return new SqliteConnectionStringBuilder {
            DataSource = _path, Pooling = false, DefaultTimeout = timeoutSeconds
        }.ConnectionString;
    }

    private SqlSession NewSession(int timeoutSeconds) {
        return new SqlSession(new DataSourceSqlDatabase(new SqliteDataSource(ConnectionString(timeoutSeconds))));
    }
}
