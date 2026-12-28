using AwesomeAssertions;
using Elarion.Coordination.PostgreSql;
using Elarion.Coordination.PostgreSql.Migrations;
using Elarion.Migrations;
using Elarion.Sql.PostgreSql;
using Elarion.Sql.Sqlite;
using Elarion.Tests.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Npgsql;
using Xunit;

namespace Elarion.Tests.Coordination;

/// <summary>
/// The role leases' migration stream (ADR-0143, ADR-0145) on PostgreSQL: <c>elarion_role_leases</c> is version 1 of
/// <c>Elarion.Coordination</c>, recorded in a history of its own, and version 2 drops the address of the holder (ADR-0310); a
/// database whose EF Core model created the table keeps it and its leases. Docker-gated; each test gets a database of its own.
/// </summary>
[Trait("Category", "Integration")]
public sealed class PostgreSqlRoleLeaseMigrationStreamTests(PostgreSqlMigrationsFixture fixture)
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
        services.AddElarionPostgreSqlRoleLease(options => options.RoleName = "maintenance");
        services.AddElarionPostgreSqlRoleLease(options => options.RoleName = "market-feed");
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
            .Should().Equal(("Elarion.Coordination", "1", MigrationOutcome.Applied),
                ("Elarion.Coordination", "2", MigrationOutcome.Applied));
        (await ScalarAsync<long>(connectionString,
                "SELECT count(*) FROM information_schema.tables WHERE table_schema = 'public' AND table_name = 'elarion_role_leases'"))
            .Should().Be(1);
        (await ScalarAsync<string>(connectionString,
                "SELECT string_agg(version, ',' ORDER BY version) FROM elarion_coordination_schema_history"))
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
    public async Task TableAnEfCoreModelCreated_IsTakenOver_WithItsLeases() {
        var connectionString = await CreateDatabaseAsync();
        // The table as UseElarionRoleLeases / [GenerateElarionRoleLeases] created it with its defaults, with a lease
        // another instance holds far into the future.
        await using (var connection = new NpgsqlConnection(connectionString)) {
            await connection.OpenAsync(Ct);
            await using var command = new NpgsqlCommand(
                """
                CREATE TABLE elarion_role_leases (
                    role character varying(128) NOT NULL,
                    owner character varying(256) NOT NULL,
                    address character varying(512),
                    expires_on_utc timestamp with time zone NOT NULL,
                    CONSTRAINT "PK_elarion_role_leases" PRIMARY KEY (role));
                INSERT INTO elarion_role_leases (role, owner, address, expires_on_utc)
                    VALUES ('legacy-role', 'legacy-instance', 'http://10.0.0.9:8080', now() + interval '1 day');
                """, connection);
            await command.ExecuteNonQueryAsync(Ct);
        }

        await using var host = BuildHost(connectionString);
        (await host.GetRequiredService<IMigrationRunner>().MigrateAsync(Ct)).Should().HaveCount(2);

        (await ScalarAsync<long>(connectionString, "SELECT count(*) FROM elarion_role_leases")).Should().Be(1);

        // The lease works on the row it took over: the legacy holder keeps the role.
        var lease = new PostgreSqlRoleLease(
            host.GetRequiredService<IServiceScopeFactory>(),
            new RoleLeaseOptions { RoleName = "legacy-role", InstanceId = "new-instance" },
            new FakeTimeProvider(DateTimeOffset.UtcNow),
            NullLogger<PostgreSqlRoleLease>.Instance);
        (await lease.TryAcquireOrRenewAsync(Ct)).Should().BeFalse();
        lease.CurrentHolder.Should().Be("legacy-instance");
    }

    [Fact]
    public async Task Spec0157_FR012_Version2_DropsTheAddress_AndKeepsTheRows() {
        var connectionString = await CreateDatabaseAsync();
        await using var host = BuildHost(connectionString);
        await host.GetRequiredService<IMigrationRunner>().MigrateAsync(Ct);
        // The database as the version before left it: version 1 alone, a column with an address, one role held and one free.
        await using (var connection = new NpgsqlConnection(connectionString)) {
            await connection.OpenAsync(Ct);
            await using var command = new NpgsqlCommand(
                """
                DELETE FROM elarion_coordination_schema_history WHERE version = '2';
                ALTER TABLE elarion_role_leases ADD COLUMN address character varying(512);
                INSERT INTO elarion_role_leases (role, owner, address, expires_on_utc)
                    VALUES ('market-feed', 'node-a', 'http://10.0.0.1:8080', now() + interval '1 day'),
                           ('maintenance', 'node-b', NULL, now() - interval '1 day');
                """, connection);
            await command.ExecuteNonQueryAsync(Ct);
        }

        var applied = await host.GetRequiredService<IMigrationRunner>().MigrateAsync(Ct);

        applied.Select(result => (result.Step.Version, result.Outcome)).Should().Equal(("2", MigrationOutcome.Applied));
        (await ScalarAsync<string>(connectionString,
                "SELECT string_agg(column_name, ',' ORDER BY column_name) FROM information_schema.columns WHERE table_name = 'elarion_role_leases'"))
            .Should().Be("expires_on_utc,owner,role");
        (await ScalarAsync<string>(connectionString, "SELECT string_agg(role || '=' || owner, ',' ORDER BY role) FROM elarion_role_leases"))
            .Should().Be("maintenance=node-b,market-feed=node-a");
        (await LeaseOf("market-feed").TryAcquireOrRenewAsync(Ct)).Should().BeFalse("node-a still holds it");
        (await LeaseOf("maintenance").TryAcquireOrRenewAsync(Ct)).Should().BeTrue("the hold of node-b is over");

        PostgreSqlRoleLease LeaseOf(string role) {
            return new PostgreSqlRoleLease(host.GetRequiredService<IServiceScopeFactory>(),
                new RoleLeaseOptions { RoleName = role, InstanceId = "node-c" },
                new FakeTimeProvider(DateTimeOffset.UtcNow), NullLogger<PostgreSqlRoleLease>.Instance);
        }
    }
}

/// <summary>
/// The role leases keep their table on PostgreSQL only: on SQLite, the stream's step refuses at the host's first start
/// with a message naming the store (ADR-0145).
/// </summary>
public sealed class SqliteRoleLeaseMigrationStreamTests(SqliteMigrationsFixture fixture)
    : IClassFixture<SqliteMigrationsFixture> {
    [Fact]
    public async Task Step_OnSqlite_RefusesWithAMessageNamingTheStore() {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddElarionSqlite(fixture.CreateConnectionString());
        services.AddElarionMigrations(options => options.ApplyOnStartup = false);
        services.AddElarionPostgreSqlRoleLease(options => options.RoleName = "role");
        await using var host = services.BuildServiceProvider();

        var migrate = () => host.GetRequiredService<IMigrationRunner>().MigrateAsync(TestContext.Current.CancellationToken);

        var failure = await migrate.Should().ThrowAsync<MigrationExecutionException>();
        failure.Which.InnerException.Should().BeOfType<NotSupportedException>()
            .Which.Message.Should().StartWith("The Elarion role lease store").And.Contain("PostgreSQL");
    }
}

/// <summary>The role-lease registrations add the store's stream and its steps once, however many leases.</summary>
public sealed class RoleLeaseRegistrationTests {
    [Fact]
    public void SeveralLeases_RegisterTheStreamAndItsSteps_Once() {
        var services = new ServiceCollection();

        services.AddElarionPostgreSqlRoleLease(options => options.RoleName = "maintenance");
        services.AddElarionPostgreSqlRoleLease(options => options.RoleName = "market-feed");

        using var provider = services.BuildServiceProvider();
        var stream = provider.GetServices<MigrationStream>().Should().ContainSingle().Subject;
        stream.Should().BeSameAs(RoleLeaseMigrations.Stream);
        stream.Name.Should().Be("Elarion.Coordination");
        stream.Schema.Should().BeNull();
        stream.HistoryTableName.Should().Be("elarion_coordination_schema_history");
        provider.GetServices<ICodeMigration>().Select(static step => (step.GetType(), step.Version)).Should().Equal(
            (typeof(RoleLeasesTableMigration), "1"), (typeof(DropHolderAddressMigration), "2"));
    }
}
