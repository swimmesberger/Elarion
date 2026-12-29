using System.Data.Common;
using AwesomeAssertions;
using Elarion.Sql.PostgreSql;
using Elarion.Sql.Sqlite;
using Elarion.Testing.PostgreSql;
using Elarion.Testing.Sql;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

namespace Elarion.Tests.Testing;

/// <summary>The fixture on SQLite: database files in a temporary folder; always runs.</summary>
public sealed class SqliteElarionTestFixtureTests : ElarionTestFixtureScenarios {
    protected override TestDatabaseServer Server => SqliteTestServer.Default;

    protected override string CreateTablesSql =>
        """
        CREATE TABLE statuses (code TEXT PRIMARY KEY, label TEXT NOT NULL);
        CREATE TABLE orders (id INTEGER PRIMARY KEY AUTOINCREMENT, status TEXT NOT NULL REFERENCES statuses (code));
        CREATE TABLE notes (id INTEGER PRIMARY KEY AUTOINCREMENT, note TEXT NOT NULL);
        """;

    protected override void AddProvider(IServiceCollection services) {
        services.AddElarionSqlite("Data Source=" + Path.Combine(Path.GetTempPath(), "elarion-not-the-test-database.db"));
    }

    protected override DbConnection CreateConnection(string connectionString) {
        return new SqliteConnection(connectionString);
    }
}

/// <summary>
/// The fixture on PostgreSQL: the server's container, started on first use; skips without a container runtime.
/// </summary>
[Trait("Category", "Integration")]
public sealed class PostgreSqlElarionTestFixtureTests : ElarionTestFixtureScenarios {
    protected override TestDatabaseServer Server => PostgreSqlTestServer.Default;

    protected override string CreateTablesSql =>
        """
        CREATE TABLE statuses (code text PRIMARY KEY, label text NOT NULL);
        CREATE TABLE orders (id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY, status text NOT NULL REFERENCES statuses (code));
        CREATE TABLE notes (id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY, note text NOT NULL);
        """;

    protected override void AddProvider(IServiceCollection services) {
        services.AddElarionPostgreSql("Host=localhost;Database=not_the_test_database;Username=test;Password=test");
    }

    protected override DbConnection CreateConnection(string connectionString) {
        return new NpgsqlConnection(connectionString);
    }

    [Fact]
    public async Task AServerThatCannotBeReached_MakesTheFixtureUnavailable_InsteadOfFailingIt() {
        await using var server = new PostgreSqlTestServer(new PostgreSqlTestServerOptions {
            ConnectionString = "Host=127.0.0.1;Port=1;Database=postgres;Username=test;Password=test;Timeout=2"
        });
        await using var host = new UnreachableHost(server);

        await host.InitializeAsync();

        host.UnavailableReason.Should().Contain("unavailable");
        var database = () => host.Database;
        database.Should().Throw<InvalidOperationException>().WithMessage("*unavailable*");
    }

    private sealed class UnreachableHost(TestDatabaseServer server) : ElarionTestFixture(server) {
        protected override ValueTask<IServiceProvider> StartHostAsync(ElarionTestDatabase database,
            CancellationToken cancellationToken) {
            throw new InvalidOperationException("The host is not started without a database.");
        }
    }
}
