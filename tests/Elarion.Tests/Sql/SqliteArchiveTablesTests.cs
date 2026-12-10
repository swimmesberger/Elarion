using Elarion.Sql;
using Elarion.Sql.Sqlite;
using Microsoft.Data.Sqlite;

namespace Elarion.Tests.SqlMapping;

/// <summary>
/// The acceptance scenarios of spec 0028 on SQLite (in-process, a database file per test), where a move is a copy and
/// a delete in one transaction.
/// </summary>
public sealed class SqliteArchiveTablesTests : SqlArchiveTablesTests, IDisposable {
    private readonly string _path = Path.Combine(
        Path.GetTempPath(), "elarion_sqlite_archive_" + Guid.CreateVersion7().ToString("N") + ".db");

    public SqliteArchiveTablesTests() {
        using var connection = new SqliteConnection(ConnectionString);
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText =
            """
            PRAGMA journal_mode = WAL;

            CREATE TABLE archive_orders (
                id TEXT PRIMARY KEY,
                customer TEXT NOT NULL,
                status TEXT NOT NULL,
                shipped_at TEXT NULL,
                version INTEGER NOT NULL
            );
            CREATE TABLE archive_orders_archive (
                id TEXT NOT NULL,
                customer TEXT NOT NULL,
                status TEXT NOT NULL,
                shipped_at TEXT NULL,
                version INTEGER NOT NULL,
                archived_at TEXT NOT NULL,
                archived_by TEXT NULL
            );
            CREATE TABLE archive_order_notes (order_id TEXT NOT NULL REFERENCES archive_orders (id), text TEXT NOT NULL);

            CREATE TABLE archive_order_lines (
                order_id TEXT NOT NULL,
                line INTEGER NOT NULL,
                sku TEXT NOT NULL,
                PRIMARY KEY (order_id, line)
            );
            CREATE TABLE archive_order_lines_archive (
                order_id TEXT NOT NULL,
                line INTEGER NOT NULL,
                sku TEXT NOT NULL,
                archived_at TEXT NOT NULL,
                archived_by TEXT NULL
            );

            CREATE TABLE archive_events (
                id INTEGER PRIMARY KEY,
                name TEXT NOT NULL,
                source TEXT NOT NULL DEFAULT 'system',
                name_length INTEGER GENERATED ALWAYS AS (length(name)) STORED
            );
            CREATE TABLE archive_events_history (
                id INTEGER NOT NULL,
                name TEXT NOT NULL,
                source TEXT NOT NULL,
                name_length INTEGER NULL,
                archived_at TEXT NOT NULL,
                archived_by TEXT NULL
            );
            """;
        command.ExecuteNonQuery();
    }

    private string ConnectionString =>
        new SqliteConnectionStringBuilder { DataSource = _path, Pooling = false, ForeignKeys = true }.ConnectionString;

    protected override bool IsAvailable => true;

    protected override string SkipReason => "";

    private protected override SqlSession NewSession() {
        return new SqlSession(new DataSourceSqlDatabase(new SqliteDataSource(ConnectionString)));
    }

    public void Dispose() {
        foreach (var suffix in new[] { "", "-wal", "-shm" })
            if (File.Exists(_path + suffix))
                File.Delete(_path + suffix);
    }
}
