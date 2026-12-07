using Elarion.Sql;
using Elarion.Sql.Sqlite;
using Microsoft.Data.Sqlite;

namespace Elarion.Tests.SqlMapping;

/// <summary>The acceptance scenarios of spec 0010 on SQLite (in-process, a database file per test).</summary>
public sealed class SqliteKeyStatementsTests : SqlKeyStatementsTests, IDisposable {
    private readonly string _path = Path.Combine(
        Path.GetTempPath(), "elarion_sqlite_keys_" + Guid.CreateVersion7().ToString("N") + ".db");

    public SqliteKeyStatementsTests() {
        CreateSchema(ConnectionString);
    }

    /// <summary>Creates the tables of the key statement records in the database of <paramref name="connectionString"/>.</summary>
    internal static void CreateSchema(string connectionString) {
        using var connection = new SqliteConnection(connectionString);
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText =
            """
            PRAGMA journal_mode = WAL;

            CREATE TABLE key_orders (
                id TEXT PRIMARY KEY,
                customer TEXT NOT NULL,
                status TEXT NOT NULL,
                shipped_at TEXT NULL,
                version INTEGER NOT NULL
            );

            CREATE TABLE key_order_lines (
                order_id TEXT NOT NULL,
                line INTEGER NOT NULL,
                sku TEXT NOT NULL,
                quantity INTEGER NOT NULL,
                PRIMARY KEY (order_id, line)
            );

            CREATE TABLE key_countries (
                code TEXT PRIMARY KEY,
                name TEXT NOT NULL
            );

            CREATE TABLE key_events (
                id INTEGER PRIMARY KEY,
                name TEXT NOT NULL,
                source TEXT NOT NULL DEFAULT 'system',
                name_length INTEGER GENERATED ALWAYS AS (length(name)) STORED
            );

            CREATE TABLE key_counters (
                name TEXT PRIMARY KEY,
                value INTEGER NOT NULL
            );

            CREATE TABLE key_line_notes (
                id TEXT PRIMARY KEY,
                order_id TEXT NOT NULL,
                line INTEGER NOT NULL,
                text TEXT NOT NULL
            );

            CREATE TABLE key_categories (
                id TEXT PRIMARY KEY,
                parent_id TEXT NULL REFERENCES key_categories (id),
                name TEXT NOT NULL
            );

            CREATE TABLE key_tickets (
                id TEXT PRIMARY KEY,
                title TEXT NOT NULL
            );

            CREATE TABLE key_ticket_comments (
                id TEXT PRIMARY KEY,
                ticket_id TEXT NOT NULL REFERENCES key_tickets (id),
                body TEXT NOT NULL
            );
            """;
        command.ExecuteNonQuery();
    }

    private string ConnectionString =>
        new SqliteConnectionStringBuilder { DataSource = _path, Pooling = false }.ConnectionString;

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
