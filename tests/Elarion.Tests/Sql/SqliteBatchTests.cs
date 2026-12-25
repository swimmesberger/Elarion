using AwesomeAssertions;
using Elarion.Sql;
using Elarion.Sql.Sqlite;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Elarion.Tests.SqlMapping;

/// <summary>Spec 0103 on SQLite (a database file per test): the shared scenarios, and what holds only there.</summary>
public sealed class SqliteBatchTests : SqlBatchTests, IDisposable {
    private readonly string _path = Path.Combine(
        Path.GetTempPath(), "elarion_sqlite_batch_" + Guid.CreateVersion7().ToString("N") + ".db");

    public SqliteBatchTests() {
        using var connection = new SqliteConnection(ConnectionString);
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = Schema;
        command.ExecuteNonQuery();
    }

    protected override bool IsAvailable => true;

    protected override string SkipReason => "";

    private string ConnectionString => new SqliteConnectionStringBuilder { DataSource = _path, Pooling = false }.ConnectionString;

    private protected override SqlSession NewSession() {
        return new SqlSession(new DataSourceSqlDatabase(new SqliteDataSource(ConnectionString)));
    }

    // FR-007: a batch without statements never touches the connection, so one that cannot open is no obstacle.
    [Fact]
    public async Task AnEmptyBatch_RunsWithoutTheConnection() {
        await using var connection = new SqliteConnection("Data Source=/nowhere/at/all.db;Mode=ReadOnly");
        var batch = connection.AsSqlSession().CreateBatch();

        await batch.RunAsync(Ct);

        batch.Failed.Should().BeNull();
    }

    // FR-008, FR-015: no statement failed when the connection did not open.
    [Fact]
    public async Task AConnectionThatDoesNotOpen_FailsTheBatch_ButNoStatement() {
        await using var connection = new SqliteConnection("Data Source=/nowhere/at/all.db;Mode=ReadOnly");
        var batch = connection.AsSqlSession().CreateBatch();
        var value = batch.QueryValue<int>($"SELECT 1");

        var run = () => batch.RunAsync(Ct);

        await run.Should().ThrowAsync<SqliteException>();
        batch.Failed.Should().BeNull();
        var read = () => value.Value;
        read.Should().Throw<InvalidOperationException>().WithInnerException<SqliteException>();
    }

    // FR-025: a read that fails takes the batch's own transaction back; on PostgreSQL it was committed by then.
    [Fact]
    public async Task AReadThatFailsAfterAWrite_TakesTheWriteBack() {
        await using var session = NewSession();
        var batch = session.CreateBatch();
        batch.Execute(InsertRow("a", 1));
        var none = batch.QueryValue<int>($"SELECT amount FROM batch_rows WHERE run = {"none"}");

        var run = () => batch.RunAsync(Ct);

        await run.Should().ThrowAsync<InvalidOperationException>().WithMessage("*no row*");
        batch.Failed.Should().BeSameAs(none);
        (await StoredAsync()).Should().BeEmpty();
    }

    // A connection the caller owns is opened for the batch and closed after it, as for a single statement.
    [Fact]
    public async Task AClosedConnection_IsOpenedForTheBatch_AndClosedAgain() {
        await using var connection = new SqliteConnection(ConnectionString);
        var batch = connection.AsSqlSession().CreateBatch();
        var value = batch.QueryValue<int>($"SELECT 1");

        await batch.RunAsync(Ct);

        value.Value.Should().Be(1);
        connection.State.Should().Be(System.Data.ConnectionState.Closed);
    }

    // An array parameter is refused before anything runs, and the refusal names its statement.
    [Fact]
    public async Task AnArrayParameter_IsRefusedBeforeAnyStatementRuns() {
        await using var session = NewSession();
        int[] amounts = [1];
        var batch = session.CreateBatch();
        batch.Execute(InsertRow("a", 1));
        var array = batch.Execute($"DELETE FROM batch_rows WHERE amount = ANY({SqlArray.Of(amounts)})");

        var run = () => batch.RunAsync(Ct);

        await run.Should().ThrowAsync<NotSupportedException>();
        batch.Failed.Should().BeSameAs(array);
        (await StoredAsync()).Should().BeEmpty();
    }

    public void Dispose() {
        SqliteConnection.ClearAllPools();
        foreach (var suffix in new[] { "", "-journal", "-wal", "-shm" })
            if (File.Exists(_path + suffix))
                File.Delete(_path + suffix);
    }

    // FR-030: a provider without array parameters refuses the statement before any runs.
    [Fact]
    public async Task ADeclaredQueryWithAnArray_IsRefusedByName_BeforeAnyStatementRuns() {
        await using var session = NewSession();
        var batch = session.CreateBatch();
        batch.Execute(InsertRow("a", 1));
        var refused = batch.Add(BatchQueries.WithAmounts(Run, [1]));

        var run = () => batch.RunAsync(Ct);

        await run.Should().ThrowAsync<NotSupportedException>().WithMessage("*BatchQueries.WithAmounts*'amounts'*");
        batch.Failed.Should().BeSameAs(refused);
        (await StoredAsync()).Should().BeEmpty();
    }
}
