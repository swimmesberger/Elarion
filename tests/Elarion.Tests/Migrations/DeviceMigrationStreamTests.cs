using System.Security.Cryptography;
using System.Text;
using AwesomeAssertions;
using Elarion.Abstractions.Protection;
using Elarion.Devices;
using Elarion.Devices.PostgreSql;
using Elarion.Devices.Updates;
using Elarion.Migrations;
using Elarion.Sql.PostgreSql;
using Elarion.Sql.Sqlite;
using Elarion.Tests.Devices;
using Elarion.Tests.Protection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Npgsql;
using Xunit;

namespace Elarion.Tests.Migrations;

/// <summary>
/// The device store's migration stream (ADR-0143, ADR-0145, ADR-0269): its tables are the stream <c>Elarion.Devices</c>,
/// recorded in a history of its own; a database whose EF Core model created the first ones keeps them and their rows, and
/// the devices of an earlier version are adopted. Docker-gated; each test gets a database of its own.
/// </summary>
[Trait("Category", "Integration")]
public sealed class PostgreSqlDeviceMigrationStreamTests(PostgreSqlMigrationsFixture fixture)
    : IClassFixture<PostgreSqlMigrationsFixture> {
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private async Task<string> CreateDatabaseAsync() {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);
        return await fixture.CreateDatabaseAsync(Ct);
    }

    private static ServiceProvider BuildHost(string connectionString, IColumnProtector? protector = null) {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddElarionPostgreSql(connectionString);
        services.AddElarionMigrations(options => options.ApplyOnStartup = false);
        services.AddElarionPostgreSqlDevices(static options => options.AllowDeviceKeys = true);
        services.AddSingleton<TimeProvider>(new FakeTimeProvider(DateTimeOffset.UtcNow));
        services.AddSingleton(protector ?? ProtectionTestKeys.Ephemeral());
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
            .Should().Equal(("Elarion.Connections", "1", MigrationOutcome.Applied),
                ("Elarion.Devices", "1", MigrationOutcome.Applied),
                ("Elarion.Devices", "2", MigrationOutcome.Applied),
                ("Elarion.Devices", "3", MigrationOutcome.Applied),
                ("Elarion.Devices", "4", MigrationOutcome.Applied),
                ("Elarion.Devices", "5", MigrationOutcome.Applied),
                ("Elarion.Devices.Work", "1", MigrationOutcome.Applied),
                ("Elarion.Devices.Work", "2", MigrationOutcome.Applied),
                ("Elarion.Queues", "1", MigrationOutcome.Applied),
                ("Elarion.Queues", "2", MigrationOutcome.Applied));
        (await ScalarAsync<long>(connectionString,
                "SELECT count(*) FROM information_schema.tables "
                + "WHERE table_name IN ('elarion_devices', 'elarion_device_keys', 'elarion_device_pairing_codes', "
                + "'elarion_device_status', 'elarion_device_history', 'elarion_device_configurations', "
                + "'elarion_device_commands')"))
            .Should().Be(7);
        (await ScalarAsync<string>(connectionString,
                "SELECT string_agg(version, ',' ORDER BY version) FROM elarion_devices_schema_history"))
            .Should().Be("1,2,3,4,5");
        (await ScalarAsync<string>(connectionString,
                "SELECT string_agg(version, ',' ORDER BY version) FROM elarion_device_work_schema_history"))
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
        (await host.GetRequiredService<IMigrationRunner>().MigrateAsync(Ct)).Should().HaveCount(10);

        // No second copy of an index the EF Core model created, and the one version 3 adds.
        (await ScalarAsync<long>(connectionString,
                "SELECT count(*) FROM pg_indexes "
                + "WHERE tablename IN ('elarion_device_keys', 'elarion_device_pairing_codes')"))
            .Should().Be(5);
        var match = await host.GetRequiredService<IDeviceCredentials>().FindKeyAsync("legacy-device", Ct);
        match!.Key.ToArray().Should().Equal(1, 2);
        match.Device.Kind.Should().Be(Device.UnassignedKind);
        (await ScalarAsync<string>(connectionString, "SELECT device_id FROM elarion_device_pairing_codes"))
            .Should().Be("legacy-device");
    }

    // Nothing would send or end a command that has no message.
    [Fact]
    public async Task Spec0142_FR023_ACommandThatWasOpen_EndsAsCancelled_AndSaysWhy_WhenCommandsMoveToTheQueue() {
        var connectionString = await CreateDatabaseAsync();
        await using (var before = BuildHost(connectionString)) {
            await before.GetRequiredService<IMigrationRunner>().MigrateAsync(Ct);
        }

        // Takes version 2 back.
        await ExecuteAsync(connectionString, "DELETE FROM elarion_device_work_schema_history WHERE version = '2'");
        await ExecuteAsync(connectionString,
            """CREATE INDEX "IX_elarion_device_commands_expires_at" ON elarion_device_commands (expires_at) WHERE state < 3""");
        await ExecuteAsync(connectionString,
            """CREATE UNIQUE INDEX "UX_elarion_device_commands_sent" ON elarion_device_commands (device_id) WHERE state IN (1, 2)""");
        await ExecuteAsync(connectionString, """
            INSERT INTO elarion_device_commands (id, device_id, kind, name, arguments, state, runs_for, created_at, expires_at)
            SELECT gen_random_uuid(), 'device-' || n, 'valve', 'open', '{}', n, interval '1 minute', now(), now() + interval '1 hour'
            FROM generate_series(0, 3) n
            """);
        await using var host = BuildHost(connectionString);

        (await host.GetRequiredService<IMigrationRunner>().MigrateAsync(Ct)).Should().ContainSingle();

        (await ScalarAsync<string>(connectionString, """
                SELECT string_agg(device_id || ':' || state || ':' || (ended_at IS NOT NULL) || ':' || (error LIKE '%Send it again.'), ','
                    ORDER BY device_id) FROM elarion_device_commands WHERE error IS NOT NULL
                """))
            .Should().Be("device-0:6:true:true,device-1:6:true:true,device-2:6:true:true");
        (await ScalarAsync<long>(connectionString, "SELECT count(*) FROM elarion_device_commands WHERE state = 3 AND error IS NULL"))
            .Should().Be(1, "what had ended stays as it was");
    }

    // Spec 0111, FR-035 to FR-037: a database of the version before with devices of every kind, whose nodes keep running.
    [Fact]
    public async Task DevicesOfTheVersionBefore_AreAdopted_AndKeepSigningIn() {
        var connectionString = await CreateVersionTwoDatabaseAsync(await CreateDatabaseAsync());
        var protector = ProtectionTestKeys.Ephemeral();
        var keys = Enumerable.Range(0, 20).ToDictionary(static i => i == 0 ? "site.7" : $"meter-{i}",
            static _ => RandomNumberGenerator.GetBytes(32));
        foreach (var (id, key) in keys) await PairAsAnOlderNodeAsync(connectionString, protector, id, key);
        await IssueAsAnOlderNodeAsync(connectionString, "PENDING2", "waiting");
        await IssueAsAnOlderNodeAsync(connectionString, "ROTATE22", "meter-1");
        await using var host = BuildHost(connectionString, protector);
        (await host.GetRequiredService<IMigrationRunner>().MigrateAsync(Ct)).Should().HaveCount(3);
        await using var caller = new DeviceCaller(host);

        var devices = (await caller.Devices.ListAsync(cancellationToken: Ct)).Items;
        devices.Should().HaveCount(21).And.OnlyContain(static device =>
            device.NeedsKind && device.Kind == Device.UnassignedKind && device.Name == device.Id
            && device.LastSeenAt == null && device.Presence == DevicePresence.Unknown); // spec 0120, FR-040
        devices.Where(static device => device.State == DeviceState.Pending).Should().ContainSingle()
            .Which.Id.Should().Be("waiting");
        foreach (var (id, key) in keys) (await caller.SignsInWithKeyAsync(id, key)).Should().BeTrue();

        // A code issued before works, and the kind is assigned once.
        (await caller.Devices.PairAsync(new DevicePairingRequest { Code = "PENDING2" }, Ct)).Value.Device.Id
            .Should().Be("waiting");
        var assigned = (await caller.Devices.AssignKindAsync("waiting", "greenhouse.valve", Ct)).Value;
        assigned.NeedsKind.Should().BeFalse();
        assigned.Kind.Should().Be("greenhouse.valve");
        (await caller.Devices.AssignKindAsync("waiting", "other", Ct)).Error.Code.Should().Be(DeviceErrorCodes.KindAssigned);

        // An id with a dot can be paired with a key and not with a token, whose credential is split at the dot.
        var code = await caller.IssueAsync("site.7");
        (await caller.Devices.PairAsync(new DevicePairingRequest { Code = code.Code }, Ct)).Error.Code
            .Should().Be(DeviceErrorCodes.IdUnsupported);
        (await caller.SignsInWithKeyAsync("site.7", keys["site.7"])).Should().BeTrue();
        (await caller.Devices.PairAsync(
            new DevicePairingRequest { Code = code.Code, Credential = DeviceCredentialKind.Key }, Ct)).IsSuccess.Should().BeTrue();
    }

    [Fact]
    public async Task ADeviceANodeOfTheVersionBeforePairsLater_IsAdoptedWhenItSignsIn() {
        var connectionString = await CreateDatabaseAsync();
        var protector = ProtectionTestKeys.Ephemeral();
        await using var host = BuildHost(connectionString, protector);
        await host.GetRequiredService<IMigrationRunner>().MigrateAsync(Ct);
        await using var caller = new DeviceCaller(host);
        var withToken = await caller.CreateAsync();
        var token = (await caller.PairAsync(withToken.Id, sendToken: false)).Token!;
        var usedHere = await caller.IssueAsync(withToken.Id);
        (await caller.Devices.PairAsync(new DevicePairingRequest { Code = usedHere.Code, Token = token }, Ct))
            .IsSuccess.Should().BeTrue();
        byte[] added = RandomNumberGenerator.GetBytes(32), rotated = RandomNumberGenerator.GetBytes(32);

        (await ClaimAsAnOlderNodeAsync(connectionString, usedHere.Code)).Should().BeNull("a used code is used there too");
        await PairAsAnOlderNodeAsync(connectionString, protector, "added", added);
        await PairAsAnOlderNodeAsync(connectionString, protector, withToken.Id, rotated);
        await IssueAsAnOlderNodeAsync(connectionString, "LATER234", "later");

        (await caller.SignsInWithKeyAsync("added", added)).Should().BeTrue();
        (await caller.Devices.FindAsync("added", Ct))!.NeedsKind.Should().BeTrue();
        (await caller.SignsInWithKeyAsync(withToken.Id, rotated)).Should().BeTrue();
        (await caller.SignsInAsync(withToken.Id, token)).Should().BeFalse("the older node paired it again");
        (await caller.Devices.FindAsync(withToken.Id, Ct))!.Name.Should().Be(withToken.Name);
        (await caller.Devices.PairAsync(new DevicePairingRequest { Code = "LATER234" }, Ct)).Value.Device.NeedsKind
            .Should().BeTrue();
    }

    // Takes version 3 back, so that the database is the one version 2 left, with its history.
    private static async Task<string> CreateVersionTwoDatabaseAsync(string connectionString) {
        await using (var host = BuildHost(connectionString)) {
            await host.GetRequiredService<IMigrationRunner>().MigrateAsync(Ct);
        }

        await ExecuteAsync(connectionString,
            "DROP TABLE elarion_device_status, elarion_device_history, elarion_devices");
        await ExecuteAsync(connectionString, """
            ALTER TABLE elarion_device_pairing_codes
                DROP COLUMN adopt, DROP COLUMN used_token_hash, DROP COLUMN paired_device_id, DROP COLUMN repeat_until
            """);
        await ExecuteAsync(connectionString, "DELETE FROM elarion_devices_schema_history WHERE version IN ('3', '4', '5')");
        return connectionString;
    }

    // The statements of the version before, as its nodes still send them during a rolling deployment.
    private static Task PairAsAnOlderNodeAsync(string connectionString, IColumnProtector protector, string deviceId,
        byte[] key) {
        return ExecuteAsync(connectionString, """
            INSERT INTO elarion_device_keys (device_id, protected_key, created_on_utc) VALUES ($1, $2, now())
            ON CONFLICT (device_id) DO UPDATE
            SET protected_key = EXCLUDED.protected_key, key = NULL, created_on_utc = EXCLUDED.created_on_utc
            """, deviceId, protector.Protect($"elarion.devices.key/{deviceId}", Convert.ToBase64String(key)).Stored);
    }

    private static Task IssueAsAnOlderNodeAsync(string connectionString, string code, string deviceId) {
        return ExecuteAsync(connectionString, """
            INSERT INTO elarion_device_pairing_codes (code_hash, device_id, expires_on_utc, created_on_utc)
            VALUES ($1, $2, now() + interval '10 minutes', now())
            """, HashOf(code), deviceId);
    }

    private static async Task<object?> ClaimAsAnOlderNodeAsync(string connectionString, string code) {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(Ct);
        await using var command = new NpgsqlCommand(
            "DELETE FROM elarion_device_pairing_codes WHERE code_hash = $1 AND expires_on_utc > now() RETURNING device_id",
            connection);
        command.Parameters.Add(new NpgsqlParameter { Value = HashOf(code) });
        return await command.ExecuteScalarAsync(Ct);
    }

    private static string HashOf(string code) {
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(code)));
    }

    private static async Task ExecuteAsync(string connectionString, string sql, params object[] parameters) {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(Ct);
        await using var command = new NpgsqlCommand(sql, connection);
        foreach (var parameter in parameters) command.Parameters.Add(new NpgsqlParameter { Value = parameter });
        await command.ExecuteNonQueryAsync(Ct);
    }
}

/// <summary>The device store keeps its tables on PostgreSQL only: on SQLite the step refuses, naming the store.</summary>
public sealed class SqliteDeviceMigrationStreamTests(SqliteMigrationsFixture fixture)
    : IClassFixture<SqliteMigrationsFixture> {
    // Spec 0131, FR-024.
    [Fact]
    public async Task TheStepOfTheUpdates_OnSqlite_RefusesWithAMessageNamingTheStore() {
        using var build = new DeviceBuild();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddElarionSqlite(fixture.CreateConnectionString());
        services.AddElarionMigrations(options => options.ApplyOnStartup = false);
        services.AddElarionDeviceUpdates(options => options.PublicKeys.Add(build.PublicKey));
        await using var host = services.BuildServiceProvider();

        var migrate = () => host.GetRequiredService<IMigrationRunner>().MigrateAsync(TestContext.Current.CancellationToken);

        var failure = await migrate.Should().ThrowAsync<MigrationExecutionException>();
        failure.Which.InnerException.Should().BeOfType<NotSupportedException>()
            .Which.Message.Should().StartWith("The Elarion device update store").And.Contain("PostgreSQL");
    }

    [Fact]
    public async Task TheStep_OnSqlite_RefusesWithAMessageNamingTheStore() {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddElarionSqlite(fixture.CreateConnectionString());
        services.AddElarionMigrations(options => options.ApplyOnStartup = false);
        services.AddElarionPostgreSqlDevices();
        await using var host = services.BuildServiceProvider();

        var migrate = () => host.GetRequiredService<IMigrationRunner>().MigrateAsync(TestContext.Current.CancellationToken);

        var failure = await migrate.Should().ThrowAsync<MigrationExecutionException>();
        failure.Which.InnerException.Should().BeOfType<NotSupportedException>()
            .Which.Message.Should().StartWith("The Elarion client call relay").And.Contain("Elarion.Devices").And.Contain("PostgreSQL");
    }
}
