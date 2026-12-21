using System.Data.Common;
using AwesomeAssertions;
using Elarion.Migrations;
using Elarion.Sql;
using Elarion.Sql.Sqlite;
using Elarion.Testing.Sql;
using Elarion.Tests.SqlMapping.BoundarySteps;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Elarion.Tests.Testing;

/// <summary>
/// Spec 0089, FR-030: <see cref="ElarionTestDatabase.ResetAsync"/> empties the tables over the test database's own
/// connection string, not the host's data source; on SQLite that string reaches the host's database whether it is a file
/// or a shared in-memory database, which lives only while a connection to it is open.
/// </summary>
public sealed class SqliteTestDatabaseResetTests {
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Reset_EmptiesTheTablesOfTheHostsDatabase(bool inMemory) {
        var name = "elarion_reset_" + Guid.NewGuid().ToString("N")[..12];
        var path = Path.Combine(Path.GetTempPath(), name + ".db");
        var connectionString = inMemory
            ? new SqliteConnectionStringBuilder { DataSource = name, Mode = SqliteOpenMode.Memory, Cache = SqliteCacheMode.Shared }
                .ConnectionString
            : new SqliteConnectionStringBuilder { DataSource = path }.ConnectionString;
        // Keeps the in-memory database alive across the connections of the host and of the reset.
        await using var keeper = new SqliteConnection(connectionString);
        await keeper.OpenAsync(Ct);
        try {
            var database = new TestDatabase(name, connectionString, inMemory ? name : path);
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddElarionSqlite(connectionString);
            services.AddElarionMigrations(options => {
                options.ApplyOnStartup = false;
                options.AddCodeMigrations(new ApplicationStep("1",
                    "CREATE TABLE orders (id INTEGER PRIMARY KEY AUTOINCREMENT, note TEXT NOT NULL)"));
            });
            await using var host = services.BuildServiceProvider();
            await database.MigrateAsync(host, Ct);
            await using (var scope = host.CreateAsyncScope()) {
                var session = scope.ServiceProvider.GetRequiredService<ISqlSession>();
                await session.ExecuteAsync($"INSERT INTO orders (note) VALUES ('a')", Ct);
                await session.ExecuteAsync($"INSERT INTO orders (note) VALUES ('b')", Ct);
            }

            await database.ResetAsync(host, cancellationToken: Ct);

            await using (var scope = host.CreateAsyncScope())
                (await scope.ServiceProvider.GetRequiredService<ISqlSession>()
                    .QueryValueAsync<long>($"SELECT count(*) FROM orders", Ct)).Should().Be(0L);
            await using var count = keeper.CreateCommand();
            count.CommandText = "SELECT count(*) FROM elarion_schema_history";
            ((long)(await count.ExecuteScalarAsync(Ct))!).Should().BePositive("the history is kept");
        }
        finally {
            await keeper.CloseAsync();
            SqliteConnection.ClearAllPools();
            if (!inMemory) File.Delete(path);
        }
    }

    // A database the test made itself: a connection is to it when its data source is the database's.
    private sealed class TestDatabase(string name, string connectionString, string dataSource) : ElarionTestDatabase {
        public override string Name => name;

        public override string ConnectionString => connectionString;

        protected internal override bool IsConnectionTo(DbConnection connection) {
            return string.Equals(connection.DataSource, dataSource, StringComparison.Ordinal)
                   || string.Equals(new SqliteConnectionStringBuilder(connection.ConnectionString).DataSource, dataSource,
                       StringComparison.Ordinal);
        }
    }
}
