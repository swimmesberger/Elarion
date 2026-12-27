using AwesomeAssertions;
using Elarion.Abstractions.MultiTenancy;
using Elarion.Abstractions.Pipeline;
using Elarion.Sql;
using Elarion.Sql.Sqlite;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Elarion.Tests.SqlMapping;

/// <summary>Spec 0091 on SQLite (a database file per test): the shared scenarios, and what SQLite refuses.</summary>
public sealed class SqliteInsertFromTests : SqlInsertFromTests, IDisposable {
    private readonly string _path = Path.Combine(
        Path.GetTempPath(), "elarion_sqlite_insert_from_" + Guid.CreateVersion7().ToString("N") + ".db");

    public SqliteInsertFromTests() {
        using var connection = new SqliteConnection(ConnectionString);
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = Schema("integer PRIMARY KEY");
        command.ExecuteNonQuery();
    }

    protected override bool IsAvailable => true;

    protected override string SkipReason => "";

    private string ConnectionString => new SqliteConnectionStringBuilder { DataSource = _path, Pooling = false }.ConnectionString;

    private protected override SqlSession NewSession(ITenantContext? tenant = null) {
        return new SqlSession(new DataSourceSqlDatabase(new SqliteDataSource(ConnectionString)), tenant: tenant);
    }

    // FR-020: SQLite inserts a row per statement, so the next row is read once the one before it is written.
    [Fact]
    public async Task CopyIn_OfAStream_ReadsTheStreamWhileItInserts() {
        var import = Guid.CreateVersion7();
        await using var session = NewSession();
        IUnitOfWork unitOfWork = session;
        await using var scope = await unitOfWork.BeginAsync(UnitOfWorkOptions.Default, Ct);
        var stored = new List<long>();

        await session.CopyInAsync(Watched(), Ct);

        stored.Should().Equal(0, 1, 2);

        async IAsyncEnumerable<ImportLine> Watched() {
            foreach (var line in Lines(import, 3, "w")) {
                stored.Add(await CountAsync(session, import));
                yield return line;
            }
        }
    }

    // PostgreSQL refuses the statement (21000); SQLite writes the stored row once per row of the query.
    [Fact]
    public async Task UpsertFrom_AKeyTheQueryAnswersTwice_IsUpdatedInTurn() {
        var sku = Sku("twice");
        await using var session = NewSession();

        await session.UpsertFromAsync<StockLevel>(
            $"SELECT {sku} AS sku, 1 AS quantity, 1 AS price_cents UNION ALL SELECT {sku}, 2, 2", Ct);

        (await session.FindAsync(StockLevel.ByKey(sku), Ct))!.Quantity.Should().Be(2);
    }

    [Fact]
    public async Task QueryBatches_NamesSqlite_AndSendsNothing() {
        await using var session = NewSession();
        IUnitOfWork unitOfWork = session;
        await using var scope = await unitOfWork.BeginAsync(UnitOfWorkOptions.Default, Ct);

        var read = async () => {
            await foreach (var _ in session.QueryBatchesAsync<ImportLine>(ImportLine.Select, cancellationToken: Ct)) { }
        };

        (await read.Should().ThrowAsync<NotSupportedException>()).WithMessage("SQLite*QueryUnbufferedAsync*");
    }

    public void Dispose() {
        SqliteConnection.ClearAllPools();
        foreach (var suffix in new[] { "", "-journal", "-wal", "-shm" })
            if (File.Exists(_path + suffix))
                File.Delete(_path + suffix);
    }
}
