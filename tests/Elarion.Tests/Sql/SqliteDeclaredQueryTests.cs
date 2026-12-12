using Elarion.Sql;
using Elarion.Sql.Sqlite;
using Microsoft.Data.Sqlite;

namespace Elarion.Tests.SqlMapping;

/// <summary>The acceptance scenarios of spec 0043 on SQLite (in-process, a database file per test).</summary>
public sealed class SqliteDeclaredQueryTests : SqlDeclaredQueryTests, IDisposable {
    private readonly string _path = Path.Combine(
        Path.GetTempPath(), "elarion_sqlite_queries_" + Guid.CreateVersion7().ToString("N") + ".db");

    public SqliteDeclaredQueryTests() {
        SqliteKeyStatementsTests.CreateSchema(ConnectionString);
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
