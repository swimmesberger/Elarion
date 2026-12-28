using AwesomeAssertions;
using Elarion.Sql;
using Elarion.Sql.Sqlite;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Elarion.Tests.SqlMapping;

/// <summary>Spec 0040 on SQLite (a database file per test): the shared scenarios.</summary>
public sealed class SqliteWritesTests : SqlWritesTests, IDisposable {
    private readonly string _path = Path.Combine(
        Path.GetTempPath(), "elarion_sqlite_writes_" + Guid.CreateVersion7().ToString("N") + ".db");

    public SqliteWritesTests() {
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

    [Fact]
    public async Task UpsertMany_WithAClause_IsRefused_NamingSqliteAndTheCallThatRunsThere() {
        // Spec 0140, FR-010.
        await using var session = NewSession();
        WriteSetting[] rows = [new() { Name = "a", Value = "1" }];

        foreach (var upsert in new[] {
                     async () => await session.UpsertManyAsync(rows, $"ON CONFLICT (name) DO NOTHING", Ct),
                     async () => await session.UpsertManyAsync(StreamAsync(rows), $"ON CONFLICT (name) DO NOTHING", Ct)
                 })
            (await upsert.Should().ThrowAsync<NotSupportedException>()).WithMessage("*SQLite*InsertManyAsync*");
    }

    public void Dispose() {
        SqliteConnection.ClearAllPools();
        foreach (var suffix in new[] { "", "-journal", "-wal", "-shm" })
            if (File.Exists(_path + suffix))
                File.Delete(_path + suffix);
    }
}
