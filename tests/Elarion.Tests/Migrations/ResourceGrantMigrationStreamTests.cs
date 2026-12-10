using AwesomeAssertions;
using Elarion.Abstractions.Authorization;
using Elarion.Authorization.PostgreSql;
using Elarion.Migrations;
using Elarion.Sql.PostgreSql;
using Elarion.Sql.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

namespace Elarion.Tests.Migrations;

/// <summary>
/// The resource-grants store's migration stream (ADR-0143, ADR-0145): <c>elarion_resource_grants</c> is version 1 of
/// <c>Elarion.ResourceGrants</c>, recorded in a history of its own; a database whose EF Core model created the table
/// keeps it and its shares. Docker-gated; each test gets a database of its own.
/// </summary>
[Trait("Category", "Integration")]
public sealed class PostgreSqlResourceGrantMigrationStreamTests(PostgreSqlMigrationsFixture fixture)
    : IClassFixture<PostgreSqlMigrationsFixture> {
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private async Task<string> CreateDatabaseAsync() {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);
        return await fixture.CreateDatabaseAsync(Ct);
    }

    private static ServiceProvider BuildHost(string connectionString) {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddElarionPostgreSql(connectionString);
        services.AddElarionMigrations(options => options.ApplyOnStartup = false);
        services.AddElarionPostgreSqlResourceGrants();
        return services.BuildServiceProvider();
    }

    private static async Task<T> ScalarAsync<T>(string connectionString, string sql) {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(Ct);
        await using var command = new NpgsqlCommand(sql, connection);
        return (T)(await command.ExecuteScalarAsync(Ct))!;
    }

    [Fact]
    public async Task FreshDatabase_CreatesTheTable_AndRecordsVersion1InItsOwnHistory() {
        var connectionString = await CreateDatabaseAsync();
        await using var host = BuildHost(connectionString);

        var applied = await host.GetRequiredService<IMigrationRunner>().MigrateAsync(Ct);

        applied.Select(result => (result.Step.Stream, result.Step.Version, result.Outcome))
            .Should().Equal(("Elarion.ResourceGrants", "1", MigrationOutcome.Applied));
        (await ScalarAsync<long>(connectionString,
                "SELECT count(*) FROM information_schema.tables WHERE table_name = 'elarion_resource_grants'"))
            .Should().Be(1);
        (await ScalarAsync<string>(connectionString,
                "SELECT string_agg(version, ',') FROM elarion_resource_grants_schema_history"))
            .Should().Be("1");
        (await ScalarAsync<long>(connectionString, "SELECT count(*) FROM elarion_schema_history")).Should().Be(0);
    }

    [Fact]
    public async Task SecondRun_AppliesNothing() {
        var connectionString = await CreateDatabaseAsync();
        await using (var first = BuildHost(connectionString)) {
            await first.GetRequiredService<IMigrationRunner>().MigrateAsync(Ct);
        }

        await using var second = BuildHost(connectionString);
        (await second.GetRequiredService<IMigrationRunner>().MigrateAsync(Ct)).Should().BeEmpty();
    }

    [Fact]
    public async Task TheTableAnEfCoreModelCreated_IsTakenOver_WithItsShares() {
        var connectionString = await CreateDatabaseAsync();
        // The table as ApplyElarionResourceGrants() created it with its defaults (EF Core's generated script), with a
        // share.
        await using (var connection = new NpgsqlConnection(connectionString)) {
            await connection.OpenAsync(Ct);
            await using var command = new NpgsqlCommand(
                """
                CREATE TABLE elarion_resource_grants (
                    resource_type character varying(128) NOT NULL, resource_id character varying(256) NOT NULL,
                    principal_kind character varying(32) NOT NULL, principal_id character varying(256) NOT NULL,
                    operation character varying(64) NOT NULL,
                    CONSTRAINT "PK_elarion_resource_grants"
                        PRIMARY KEY (resource_type, resource_id, principal_kind, principal_id, operation));
                CREATE INDEX ix_elarion_resource_grants_principal
                    ON elarion_resource_grants (principal_kind, principal_id);
                INSERT INTO elarion_resource_grants (resource_type, resource_id, principal_kind, principal_id, operation)
                    VALUES ('Contact', 'legacy-contact', 'role', 'Caretaker', 'read');
                """, connection);
            await command.ExecuteNonQueryAsync(Ct);
        }

        await using var host = BuildHost(connectionString);
        (await host.GetRequiredService<IMigrationRunner>().MigrateAsync(Ct)).Should().ContainSingle();

        // No second copy of an index the EF Core model created.
        (await ScalarAsync<long>(connectionString,
                "SELECT count(*) FROM pg_indexes WHERE tablename = 'elarion_resource_grants'"))
            .Should().Be(2);
        await using var scope = host.CreateAsyncScope();
        (await scope.ServiceProvider.GetRequiredService<IResourceGrantStore>()
                .GetGrantsAsync("Contact", "legacy-contact", Ct))
            .Should().Equal(new ResourceGrant("Contact", "legacy-contact", ResourcePrincipal.Role("Caretaker"),
                ResourceOperation.Read));
    }
}

/// <summary>The resource-grants store keeps its table on PostgreSQL only: on SQLite its step refuses, naming the store.</summary>
public sealed class SqliteResourceGrantMigrationStreamTests(SqliteMigrationsFixture fixture)
    : IClassFixture<SqliteMigrationsFixture> {
    [Fact]
    public async Task TheStep_OnSqlite_RefusesWithAMessageNamingTheStore() {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddElarionSqlite(fixture.CreateConnectionString());
        services.AddElarionMigrations(options => options.ApplyOnStartup = false);
        services.AddElarionPostgreSqlResourceGrants();
        await using var host = services.BuildServiceProvider();

        var migrate = () => host.GetRequiredService<IMigrationRunner>().MigrateAsync(TestContext.Current.CancellationToken);

        var failure = await migrate.Should().ThrowAsync<MigrationExecutionException>();
        failure.Which.InnerException.Should().BeOfType<NotSupportedException>()
            .Which.Message.Should().StartWith("The Elarion resource-grants store").And.Contain("PostgreSQL");
    }
}
