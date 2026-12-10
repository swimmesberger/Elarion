using Elarion.Sql;
using Elarion.Sql.Sqlite;
using Microsoft.Data.Sqlite;

namespace Elarion.Tests.SqlMapping;

/// <summary>
/// ADR-0185 on SQLite (a database file per test): the shared scenarios, the writes of many rows a row at a time and
/// the copy as the batch it falls back to.
/// </summary>
public sealed class SqliteQuotedNamesTests : SqlQuotedNamesTests, IDisposable {
    private readonly string _path = Path.Combine(
        Path.GetTempPath(), "elarion_sqlite_quoted_" + Guid.CreateVersion7().ToString("N") + ".db");

    public SqliteQuotedNamesTests() {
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

    public void Dispose() {
        SqliteConnection.ClearAllPools();
        foreach (var suffix in new[] { "", "-journal", "-wal", "-shm" })
            if (File.Exists(_path + suffix))
                File.Delete(_path + suffix);
    }
}
