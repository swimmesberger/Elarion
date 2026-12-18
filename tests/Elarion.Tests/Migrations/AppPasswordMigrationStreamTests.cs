using AwesomeAssertions;
using Elarion.AppPasswords;
using Elarion.AppPasswords.PostgreSql;
using Elarion.Migrations;
using Elarion.Sql.PostgreSql;
using Elarion.Sql.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

namespace Elarion.Tests.Migrations;

/// <summary>
/// The app-password store's migration stream (ADR-0143, ADR-0145): <c>elarion_app_passwords</c> is version 1 of
/// <c>Elarion.AppPasswords</c>, recorded in a history of its own; a database whose EF Core model created the table
/// keeps it and its rows. Docker-gated; each test gets a database of its own.
/// </summary>
[Trait("Category", "Integration")]
public sealed class PostgreSqlAppPasswordMigrationStreamTests(PostgreSqlMigrationsFixture fixture)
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
        services.AddElarionPostgreSqlAppPasswords();
        return services.BuildServiceProvider();
    }

    private static async Task<T> ScalarAsync<T>(string connectionString, string sql) {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(Ct);
        await using var command = new NpgsqlCommand(sql, connection);
        return (T)(await command.ExecuteScalarAsync(Ct))!;
    }

    [Fact]
    public async Task FreshDatabase_CreatesTheTable_AndRecordsItsVersionsInItsOwnHistory() {
        var connectionString = await CreateDatabaseAsync();
        await using var host = BuildHost(connectionString);

        var applied = await host.GetRequiredService<IMigrationRunner>().MigrateAsync(Ct);

        applied.Select(result => (result.Step.Stream, result.Step.Version, result.Outcome))
            .Should().Equal(
                ("Elarion.AppPasswords", "1", MigrationOutcome.Applied),
                ("Elarion.AppPasswords", "2", MigrationOutcome.Applied));
        (await ScalarAsync<long>(connectionString,
                "SELECT count(*) FROM information_schema.tables WHERE table_name = 'elarion_app_passwords'"))
            .Should().Be(1);
        (await ScalarAsync<string>(connectionString,
                "SELECT string_agg(version, ',' ORDER BY version) FROM elarion_app_passwords_schema_history"))
            .Should().Be("1,2");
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
    public async Task TheTableAnEfCoreModelCreated_IsTakenOver_WithItsRows() {
        var connectionString = await CreateDatabaseAsync();
        // The table as UseElarionAppPasswords() created it with its defaults (EF Core's generated script), with a row.
        await using (var connection = new NpgsqlConnection(connectionString)) {
            await connection.OpenAsync(Ct);
            await using var command = new NpgsqlCommand(
                """
                CREATE TABLE elarion_app_passwords (
                    id uuid NOT NULL, user_id character varying(256) NOT NULL, name character varying(200) NOT NULL,
                    scope character varying(200) NOT NULL, hash character varying(64) NOT NULL,
                    created_at timestamp with time zone NOT NULL, last_used_at timestamp with time zone,
                    CONSTRAINT "PK_elarion_app_passwords" PRIMARY KEY (id));
                CREATE UNIQUE INDEX "IX_elarion_app_passwords_hash" ON elarion_app_passwords (hash);
                CREATE INDEX "IX_elarion_app_passwords_user_id" ON elarion_app_passwords (user_id);
                INSERT INTO elarion_app_passwords (id, user_id, name, scope, hash, created_at)
                    VALUES ('0190f0f0-0000-7000-8000-000000000001', 'legacy-user', 'Thunderbird', 'dav', 'legacy-hash', now());
                """, connection);
            await command.ExecuteNonQueryAsync(Ct);
        }

        await using var host = BuildHost(connectionString);
        (await host.GetRequiredService<IMigrationRunner>().MigrateAsync(Ct)).Select(static result => result.Step.Version)
            .Should().Equal("1", "2");

        (await ScalarAsync<long>(connectionString, "SELECT count(*) FROM elarion_app_passwords")).Should().Be(1);
        // No second copy of an index the EF Core model created.
        (await ScalarAsync<long>(connectionString,
                "SELECT count(*) FROM pg_indexes WHERE tablename = 'elarion_app_passwords'"))
            .Should().Be(3);

        var found = await host.GetRequiredService<IAppPasswordStore>().FindByHashAsync("legacy-hash", Ct);
        found.Should().NotBeNull();
        found!.UserId.Should().Be("legacy-user");
        found.ExpiresAt.Should().BeNull("version 2 (spec 0081) gives an existing password no expiry");
        (await ScalarAsync<int>(connectionString,
                "SELECT character_maximum_length FROM information_schema.columns "
                + "WHERE table_name = 'elarion_app_passwords' AND column_name = 'scope'"))
            .Should().Be(2000);
    }
}

/// <summary>The app-password store keeps its table on PostgreSQL only: on SQLite its step refuses, naming the store.</summary>
public sealed class SqliteAppPasswordMigrationStreamTests(SqliteMigrationsFixture fixture)
    : IClassFixture<SqliteMigrationsFixture> {
    [Fact]
    public async Task TheStep_OnSqlite_RefusesWithAMessageNamingTheStore() {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddElarionSqlite(fixture.CreateConnectionString());
        services.AddElarionMigrations(options => options.ApplyOnStartup = false);
        services.AddElarionPostgreSqlAppPasswords();
        await using var host = services.BuildServiceProvider();

        var migrate = () => host.GetRequiredService<IMigrationRunner>().MigrateAsync(TestContext.Current.CancellationToken);

        var failure = await migrate.Should().ThrowAsync<MigrationExecutionException>();
        failure.Which.InnerException.Should().BeOfType<NotSupportedException>()
            .Which.Message.Should().StartWith("The Elarion app-password store").And.Contain("PostgreSQL");
    }
}
