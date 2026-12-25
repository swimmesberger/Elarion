using Elarion.Sql;
using Elarion.Sql.Sqlite;
using Microsoft.Data.Sqlite;

namespace Elarion.Tests.SqlMapping;

/// <summary>The acceptance scenarios of spec 0031 on SQLite (in-process, a database file per test).</summary>
public sealed class SqlitePagingTests : SqlPagingTests, IDisposable {
    private readonly string _path = Path.Combine(
        Path.GetTempPath(), "elarion_sqlite_paging_" + Guid.CreateVersion7().ToString("N") + ".db");

    public SqlitePagingTests() {
        using var connection = new SqliteConnection(ConnectionString);
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText =
            """
            PRAGMA journal_mode = WAL;

            CREATE TABLE paging_orders (
                id TEXT PRIMARY KEY,
                batch TEXT NOT NULL,
                customer TEXT NOT NULL,
                amount INTEGER NOT NULL,
                created_at TEXT NOT NULL,
                status TEXT NOT NULL,
                priority INTEGER NOT NULL,
                rush INTEGER NOT NULL,
                note TEXT NULL
            );
            CREATE INDEX paging_orders_batch_created ON paging_orders (batch, created_at, id);
            """;
        command.ExecuteNonQuery();
    }

    private string ConnectionString =>
        new SqliteConnectionStringBuilder { DataSource = _path, Pooling = false }.ConnectionString;

    protected override bool IsAvailable => true;

    protected override string SkipReason => "";

    protected override int StatementsOfAnEmptyOffsetPage => 1;

    private protected override SqlSession NewSession() {
        return new SqlSession(new DataSourceSqlDatabase(new SqliteDataSource(ConnectionString)));
    }

    public void Dispose() {
        foreach (var suffix in new[] { "", "-wal", "-shm" })
            if (File.Exists(_path + suffix))
                File.Delete(_path + suffix);
    }
}
