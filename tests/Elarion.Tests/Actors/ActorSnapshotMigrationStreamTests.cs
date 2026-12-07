using AwesomeAssertions;
using Elarion.Actors;
using Elarion.Actors.PostgreSql;
using Elarion.Actors.PostgreSql.Migrations;
using Elarion.Coordination.PostgreSql.Migrations;
using Elarion.Migrations;
using Elarion.Sql.PostgreSql;
using Elarion.Sql.Sqlite;
using Elarion.Tests.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

namespace Elarion.Tests.Actors;

/// <summary>
/// The actor snapshots' migration stream (ADR-0143, ADR-0145) on PostgreSQL: <c>elarion_actor_snapshots</c> is version
/// 1 of <c>Elarion.Actors</c>, recorded in a history of its own; a database whose EF Core model created the table keeps
/// it and its snapshots. Docker-gated; each test gets a database of its own.
/// </summary>
[Trait("Category", "Integration")]
public sealed class PostgreSqlActorSnapshotMigrationStreamTests(PostgreSqlMigrationsFixture fixture)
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
        services.AddElarionPostgreSqlActorSnapshots();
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
            .Should().Equal(("Elarion.Actors", "1", MigrationOutcome.Applied));
        (await ScalarAsync<long>(connectionString,
                "SELECT count(*) FROM information_schema.tables WHERE table_schema = 'public' AND table_name = 'elarion_actor_snapshots'"))
            .Should().Be(1);
        (await ScalarAsync<string>(connectionString, "SELECT string_agg(version, ',') FROM elarion_actor_schema_history"))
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
    public async Task TableAnEfCoreModelCreated_IsTakenOver_WithItsSnapshots() {
        var connectionString = await CreateDatabaseAsync();
        // The table as UseElarionActorSnapshots / [GenerateElarionActorSnapshots] created it with its defaults, with a
        // snapshot written before the takeover.
        await using (var connection = new NpgsqlConnection(connectionString)) {
            await connection.OpenAsync(Ct);
            await using var command = new NpgsqlCommand(
                """
                CREATE TABLE elarion_actor_snapshots (
                    actor_name character varying(256) NOT NULL,
                    actor_key character varying(512) NOT NULL,
                    state jsonb NOT NULL,
                    updated_on_utc timestamp with time zone NOT NULL,
                    version bigint NOT NULL,
                    CONSTRAINT "PK_elarion_actor_snapshots" PRIMARY KEY (actor_name, actor_key));
                INSERT INTO elarion_actor_snapshots (actor_name, actor_key, state, updated_on_utc, version)
                    VALUES ('Vault', 'legacy', '{"balance": 42}', now(), 7);
                """, connection);
            await command.ExecuteNonQueryAsync(Ct);
        }

        await using var host = BuildHost(connectionString);
        (await host.GetRequiredService<IMigrationRunner>().MigrateAsync(Ct)).Should().ContainSingle();

        // The store works on the row it took over: it reads it, and its version guards the next write.
        var store = host.GetRequiredService<IActorSnapshotStore>();
        var key = new ActorSnapshotKey("Vault", "legacy");
        var snapshot = await store.ReadAsync(key, Ct);
        snapshot.Should().NotBeNull();
        snapshot!.ETag.Should().Be("7");
        snapshot.Payload.Should().Contain("42");
        (await store.WriteAsync(key, """{"balance":43}""", "7", Ct)).Should().Be("8");
    }
}

/// <summary>
/// The actor snapshots keep their table on PostgreSQL only: on SQLite, the stream's step refuses at the host's first
/// start with a message naming the store (ADR-0145).
/// </summary>
public sealed class SqliteActorSnapshotMigrationStreamTests(SqliteMigrationsFixture fixture)
    : IClassFixture<SqliteMigrationsFixture> {
    [Fact]
    public async Task Step_OnSqlite_RefusesWithAMessageNamingTheStore() {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddElarionSqlite(fixture.CreateConnectionString());
        services.AddElarionMigrations(options => options.ApplyOnStartup = false);
        services.AddElarionPostgreSqlActorSnapshots();
        await using var host = services.BuildServiceProvider();

        var migrate = () => host.GetRequiredService<IMigrationRunner>().MigrateAsync(TestContext.Current.CancellationToken);

        var failure = await migrate.Should().ThrowAsync<MigrationExecutionException>();
        failure.Which.InnerException.Should().BeOfType<NotSupportedException>()
            .Which.Message.Should().StartWith("The Elarion actor snapshot store").And.Contain("PostgreSQL");
    }
}

/// <summary>The actor registrations add their stores' streams and table steps once.</summary>
public sealed class ActorSnapshotRegistrationTests {
    [Fact]
    public void AddElarionPostgreSqlActorSnapshots_RegistersTheStore_AndItsStreamAndTableStep_Once() {
        var services = new ServiceCollection();

        services.AddElarionPostgreSqlActorSnapshots();
        services.AddElarionPostgreSqlActorSnapshots();

        services.Should().ContainSingle(descriptor => descriptor.ServiceType == typeof(IActorSnapshotStore))
            .Which.ImplementationType.Should().Be<PostgreSqlActorSnapshotStore>();
        using var provider = services.BuildServiceProvider();
        var stream = provider.GetServices<MigrationStream>().Should().ContainSingle().Subject;
        stream.Should().BeSameAs(ActorSnapshotMigrations.Stream);
        stream.Name.Should().Be("Elarion.Actors");
        stream.Schema.Should().BeNull();
        stream.HistoryTableName.Should().Be("elarion_actor_schema_history");
        provider.GetServices<ICodeMigration>().Should().ContainSingle()
            .Which.Should().BeOfType<ActorSnapshotsTableMigration>()
            .Which.Version.Should().Be("1");
    }

    [Fact]
    public void SnapshotsAndHome_RegisterBothStreams() {
        var services = new ServiceCollection();

        services.AddElarionPostgreSqlActorSnapshots();
        services.AddElarionPostgreSqlActorHome();

        using var provider = services.BuildServiceProvider();
        provider.GetServices<MigrationStream>().Should()
            .BeEquivalentTo([ActorSnapshotMigrations.Stream, RoleLeaseMigrations.Stream]);
    }
}
