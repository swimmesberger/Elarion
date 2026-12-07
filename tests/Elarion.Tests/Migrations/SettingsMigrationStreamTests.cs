using AwesomeAssertions;
using Elarion.Migrations;
using Elarion.Settings;
using Elarion.Settings.Sql;
using Elarion.Sql.PostgreSql;
using Elarion.Sql.Sqlite;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

namespace Elarion.Tests.Migrations;

/// <summary>
/// The settings store's migration stream on PostgreSQL (ADR-0143, ADR-0145): the table is version 1 of the stream
/// <c>Elarion.Settings</c>, recorded in <c>elarion_settings_schema_history</c>; a database whose EF Core model created
/// the table keeps it and its rows. Docker-gated; each test gets a database of its own.
/// </summary>
[Trait("Category", "Integration")]
public sealed class PostgreSqlSettingsMigrationStreamTests(PostgreSqlMigrationsFixture fixture)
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
        services.AddElarionSqlSettings();
        return services.BuildServiceProvider();
    }

    private static async Task<object?> ScalarAsync(string connectionString, string sql) {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(Ct);
        await using var command = new NpgsqlCommand(sql, connection);
        return await command.ExecuteScalarAsync(Ct);
    }

    [Fact]
    public async Task FreshDatabase_CreatesTheTable_AndRecordsVersion1InItsOwnHistory() {
        var connectionString = await CreateDatabaseAsync();
        await using var host = BuildHost(connectionString);

        var applied = await host.GetRequiredService<IMigrationRunner>().MigrateAsync(Ct);

        applied.Select(result => (result.Step.Stream, result.Step.Version, result.Outcome))
            .Should().Equal(("Elarion.Settings", "1", MigrationOutcome.Applied));
        (await ScalarAsync(connectionString,
                "SELECT count(*) FROM information_schema.tables WHERE table_schema = 'public' AND table_name = 'elarion_settings'"))
            .Should().Be(1L);
        (await ScalarAsync(connectionString, "SELECT string_agg(version, ',') FROM elarion_settings_schema_history"))
            .Should().Be("1");
        (await ScalarAsync(connectionString, "SELECT count(*) FROM elarion_schema_history")).Should().Be(0L);

        // The store works on the table the stream created.
        await using var scope = host.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<ISettingsStore>();
        (await store.SetAsync(SettingsScope.Global, "app:title", "v", null, cancellationToken: Ct)).Version.Should().Be(1);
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
        // The table as the EF Core mapping of the removed package created it (UseElarionSettings, with its defaults).
        await using (var connection = new NpgsqlConnection(connectionString)) {
            await connection.OpenAsync(Ct);
            await using var command = new NpgsqlCommand(
                """
                CREATE TABLE elarion_settings (
                    kind character varying(64) NOT NULL, owner character varying(256) NOT NULL,
                    key character varying(512) NOT NULL, value text, protection character varying(64),
                    updated_on_utc timestamp with time zone NOT NULL, version integer NOT NULL,
                    CONSTRAINT "PK_elarion_settings" PRIMARY KEY (kind, owner, key));
                INSERT INTO elarion_settings (kind, owner, key, value, protection, updated_on_utc, version)
                    VALUES ('global', '', 'app:title', '"legacy"', NULL, now(), 4);
                """, connection);
            await command.ExecuteNonQueryAsync(Ct);
        }

        await using var host = BuildHost(connectionString);
        var applied = await host.GetRequiredService<IMigrationRunner>().MigrateAsync(Ct);

        applied.Should().ContainSingle();
        (await ScalarAsync(connectionString, "SELECT string_agg(version, ',') FROM elarion_settings_schema_history"))
            .Should().Be("1");

        // The store works on the row it took over: the version continues from the one the EF Core store left.
        await using var scope = host.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<ISettingsStore>();
        var entry = await store.GetAsync(SettingsScope.Global, "app:title", Ct);
        entry!.Value.Value.Should().Be("\"legacy\"");
        entry.Value.Version.Should().Be(4);
        (await store.SetAsync(SettingsScope.Global, "app:title", "\"new\"", null, 4, Ct)).Version.Should().Be(5);
    }
}

/// <summary>
/// The settings store's migration stream on SQLite (ADR-0145): the store keeps its table on SQLite too, so the same
/// version 1 creates it there, and takes over the table an EF Core model created on SQLite.
/// </summary>
public sealed class SqliteSettingsMigrationStreamTests(SqliteMigrationsFixture fixture)
    : IClassFixture<SqliteMigrationsFixture> {
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static ServiceProvider BuildHost(string connectionString) {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddElarionSqlite(connectionString);
        services.AddElarionMigrations(options => options.ApplyOnStartup = false);
        services.AddElarionSqlSettings();
        return services.BuildServiceProvider();
    }

    private static async Task<object?> ScalarAsync(string connectionString, string sql) {
        await using var connection = new SqliteConnection(connectionString);
        await connection.OpenAsync(Ct);
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        return await command.ExecuteScalarAsync(Ct);
    }

    [Fact]
    public async Task FreshDatabase_CreatesTheTable_AndRecordsVersion1InItsOwnHistory() {
        var connectionString = fixture.CreateConnectionString();
        await using var host = BuildHost(connectionString);

        var applied = await host.GetRequiredService<IMigrationRunner>().MigrateAsync(Ct);

        applied.Select(result => (result.Step.Stream, result.Step.Version, result.Outcome))
            .Should().Equal(("Elarion.Settings", "1", MigrationOutcome.Applied));
        (await ScalarAsync(connectionString,
                "SELECT count(*) FROM sqlite_master WHERE type = 'table' AND name = 'elarion_settings'"))
            .Should().Be(1L);
        (await ScalarAsync(connectionString, "SELECT group_concat(version) FROM elarion_settings_schema_history"))
            .Should().Be("1");

        await using var scope = host.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<ISettingsStore>();
        (await store.SetAsync(SettingsScope.Global, "app:title", "v", null, cancellationToken: Ct)).Version.Should().Be(1);
    }

    [Fact]
    public async Task SecondRun_AppliesNothing() {
        var connectionString = fixture.CreateConnectionString();
        await using (var first = BuildHost(connectionString)) {
            await first.GetRequiredService<IMigrationRunner>().MigrateAsync(Ct);
        }

        await using var second = BuildHost(connectionString);
        (await second.GetRequiredService<IMigrationRunner>().MigrateAsync(Ct)).Should().BeEmpty();
    }

    [Fact]
    public async Task TheTableAnEfCoreModelCreated_IsTakenOver_WithItsRows() {
        var connectionString = fixture.CreateConnectionString();
        // The table as the EF Core mapping of the removed package created it on SQLite, with a row the EF Core store
        // wrote (its DateTimeOffset text format).
        await using (var connection = new SqliteConnection(connectionString)) {
            await connection.OpenAsync(Ct);
            await using var command = connection.CreateCommand();
            command.CommandText =
                """
                CREATE TABLE "elarion_settings" (
                    "kind" TEXT NOT NULL, "owner" TEXT NOT NULL, "key" TEXT NOT NULL, "value" TEXT NULL,
                    "protection" TEXT NULL, "updated_on_utc" TEXT NOT NULL, "version" INTEGER NOT NULL,
                    CONSTRAINT "PK_elarion_settings" PRIMARY KEY ("kind", "owner", "key"));
                INSERT INTO elarion_settings (kind, owner, key, value, protection, updated_on_utc, version)
                    VALUES ('global', '', 'app:title', '"legacy"', NULL, '2026-01-01 10:00:00.1234567+00:00', 4);
                """;
            await command.ExecuteNonQueryAsync(Ct);
        }

        await using var host = BuildHost(connectionString);
        var applied = await host.GetRequiredService<IMigrationRunner>().MigrateAsync(Ct);

        applied.Should().ContainSingle();
        await using var scope = host.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<ISettingsStore>();
        var entry = await store.GetAsync(SettingsScope.Global, "app:title", Ct);
        entry!.Value.Value.Should().Be("\"legacy\"");
        entry.Value.Version.Should().Be(4);
        entry.Value.UpdatedOnUtc.Should().Be(new DateTimeOffset(2026, 1, 1, 10, 0, 0, TimeSpan.Zero).AddTicks(1234567));
        (await store.SetAsync(SettingsScope.Global, "app:title", "\"new\"", null, 4, Ct)).Version.Should().Be(5);
    }
}
