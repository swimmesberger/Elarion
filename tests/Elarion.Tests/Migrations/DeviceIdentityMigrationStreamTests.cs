using AwesomeAssertions;
using Elarion.Devices;
using Elarion.Devices.PostgreSql;
using Elarion.Migrations;
using Elarion.Sql.PostgreSql;
using Elarion.Sql.Sqlite;
using Elarion.Tests.Protection;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

namespace Elarion.Tests.Migrations;

/// <summary>
/// The device identity stores' migration stream (ADR-0143, ADR-0145): <c>elarion_device_keys</c> and
/// <c>elarion_device_pairing_codes</c> are the stream <c>Elarion.Devices</c>, recorded in a history of its own; a
/// database whose EF Core model created the tables keeps them and their rows. Docker-gated; each test gets a database
/// of its own.
/// </summary>
[Trait("Category", "Integration")]
public sealed class PostgreSqlDeviceIdentityMigrationStreamTests(PostgreSqlMigrationsFixture fixture)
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
        services.AddElarionPostgreSqlDeviceIdentity();
        services.AddSingleton(ProtectionTestKeys.Ephemeral());
        return services.BuildServiceProvider();
    }

    private static async Task<T> ScalarAsync<T>(string connectionString, string sql) {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(Ct);
        await using var command = new NpgsqlCommand(sql, connection);
        return (T)(await command.ExecuteScalarAsync(Ct))!;
    }

    [Fact]
    public async Task FreshDatabase_CreatesTheTables_AndRecordsItsVersionsInItsOwnHistory() {
        var connectionString = await CreateDatabaseAsync();
        await using var host = BuildHost(connectionString);

        var applied = await host.GetRequiredService<IMigrationRunner>().MigrateAsync(Ct);

        applied.Select(result => (result.Step.Stream, result.Step.Version, result.Outcome))
            .Should().Equal(("Elarion.Devices", "1", MigrationOutcome.Applied),
                ("Elarion.Devices", "2", MigrationOutcome.Applied));
        (await ScalarAsync<long>(connectionString,
                "SELECT count(*) FROM information_schema.tables "
                + "WHERE table_name IN ('elarion_device_keys', 'elarion_device_pairing_codes')"))
            .Should().Be(2);
        (await ScalarAsync<string>(connectionString,
                "SELECT string_agg(version, ',' ORDER BY version) FROM elarion_devices_schema_history"))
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
    public async Task TheTablesAnEfCoreModelCreated_AreTakenOver_WithTheirRows() {
        var connectionString = await CreateDatabaseAsync();
        // The tables as UseElarionDeviceIdentity() created them with its defaults (EF Core's generated script), with
        // a provisioned device and an outstanding code.
        await using (var connection = new NpgsqlConnection(connectionString)) {
            await connection.OpenAsync(Ct);
            await using var command = new NpgsqlCommand(
                """
                CREATE TABLE elarion_device_keys (
                    device_id character varying(128) NOT NULL, key bytea NOT NULL,
                    created_on_utc timestamp with time zone NOT NULL,
                    CONSTRAINT "PK_elarion_device_keys" PRIMARY KEY (device_id));
                CREATE TABLE elarion_device_pairing_codes (
                    code_hash character varying(64) NOT NULL, device_id character varying(128) NOT NULL,
                    expires_on_utc timestamp with time zone NOT NULL, created_on_utc timestamp with time zone NOT NULL,
                    CONSTRAINT "PK_elarion_device_pairing_codes" PRIMARY KEY (code_hash));
                CREATE INDEX "IX_elarion_device_pairing_codes_device_id" ON elarion_device_pairing_codes (device_id);
                CREATE INDEX "IX_elarion_device_pairing_codes_expires_on_utc"
                    ON elarion_device_pairing_codes (expires_on_utc);
                INSERT INTO elarion_device_keys (device_id, key, created_on_utc)
                    VALUES ('legacy-device', '\x0102'::bytea, now());
                INSERT INTO elarion_device_pairing_codes (code_hash, device_id, expires_on_utc, created_on_utc)
                    VALUES ('legacy-hash', 'legacy-device', now() + interval '1 hour', now());
                """, connection);
            await command.ExecuteNonQueryAsync(Ct);
        }

        await using var host = BuildHost(connectionString);
        (await host.GetRequiredService<IMigrationRunner>().MigrateAsync(Ct)).Should().HaveCount(2);

        // No second copy of an index the EF Core model created.
        (await ScalarAsync<long>(connectionString,
                "SELECT count(*) FROM pg_indexes "
                + "WHERE tablename IN ('elarion_device_keys', 'elarion_device_pairing_codes')"))
            .Should().Be(4);
        var key = await host.GetRequiredService<IDeviceKeyStore>().GetKeyAsync("legacy-device", Ct);
        key!.Value.ToArray().Should().Equal(1, 2);
        var claimed = await host.GetRequiredService<IPairingCodeStore>()
            .ClaimAsync("legacy-hash", DateTimeOffset.UtcNow, Ct);
        claimed!.DeviceId.Should().Be("legacy-device");
    }
}

/// <summary>The device identity stores keep their tables on PostgreSQL only: on SQLite the step refuses, naming the store.</summary>
public sealed class SqliteDeviceIdentityMigrationStreamTests(SqliteMigrationsFixture fixture)
    : IClassFixture<SqliteMigrationsFixture> {
    [Fact]
    public async Task TheStep_OnSqlite_RefusesWithAMessageNamingTheStore() {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddElarionSqlite(fixture.CreateConnectionString());
        services.AddElarionMigrations(options => options.ApplyOnStartup = false);
        services.AddElarionPostgreSqlDeviceIdentity();
        await using var host = services.BuildServiceProvider();

        var migrate = () => host.GetRequiredService<IMigrationRunner>().MigrateAsync(TestContext.Current.CancellationToken);

        var failure = await migrate.Should().ThrowAsync<MigrationExecutionException>();
        failure.Which.InnerException.Should().BeOfType<NotSupportedException>()
            .Which.Message.Should().StartWith("The Elarion device identity store").And.Contain("PostgreSQL");
    }
}
