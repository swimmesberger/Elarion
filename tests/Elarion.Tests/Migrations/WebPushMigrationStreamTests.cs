using AwesomeAssertions;
using Elarion.Migrations;
using Elarion.Settings;
using Elarion.Settings.DataProtection;
using Elarion.Sql.PostgreSql;
using Elarion.Sql.Sqlite;
using Elarion.WebPush;
using Elarion.WebPush.Sql;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

namespace Elarion.Tests.Migrations;

/// <summary>
/// The Web Push stores' migration streams on PostgreSQL (ADR-0143, ADR-0145): the subscriptions are version 1 of
/// <c>Elarion.WebPush</c>, recorded in <c>elarion_webpush_schema_history</c>, and the VAPID key pair version 1 of
/// <c>Elarion.WebPush.Keys</c>, a catalog stream (ADR-0160); a database whose EF Core model created the tables keeps them
/// and their rows. Docker-gated; each test gets a database of its own.
/// </summary>
[Trait("Category", "Integration")]
public sealed class PostgreSqlWebPushMigrationStreamTests(PostgreSqlMigrationsFixture fixture)
    : IClassFixture<PostgreSqlMigrationsFixture> {
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly string[] Indexes =
        ["IX_elarion_push_subscriptions_endpoint", "IX_elarion_push_subscriptions_user_id"];

    private async Task<string> CreateDatabaseAsync() {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);
        return await fixture.CreateDatabaseAsync(Ct);
    }

    private static ServiceProvider BuildHost(string connectionString) {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddElarionPostgreSql(connectionString);
        services.AddElarionMigrations(options => options.ApplyOnStartup = false);
        services.AddSingleton<ISettingValueProtector>(
            new DataProtectionSettingValueProtector(new EphemeralDataProtectionProvider()));
        services.AddElarionSqlWebPush(options => options.Subject = "mailto:ops@example.com");
        return services.BuildServiceProvider();
    }

    private static async Task<object?> ScalarAsync(string connectionString, string sql) {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(Ct);
        await using var command = new NpgsqlCommand(sql, connection);
        return await command.ExecuteScalarAsync(Ct);
    }

    [Fact]
    public async Task FreshDatabase_CreatesTheTablesAndIndexes_AndRecordsVersion1InItsOwnHistory() {
        var connectionString = await CreateDatabaseAsync();
        await using var host = BuildHost(connectionString);

        var applied = WebPushSteps.In(await host.GetRequiredService<IMigrationRunner>().MigrateAsync(Ct));

        applied.Select(result => (result.Step.Stream, result.Step.Version, result.Outcome))
            .Should().BeEquivalentTo([
                ("Elarion.WebPush", "1", MigrationOutcome.Applied), ("Elarion.WebPush.Keys", "1", MigrationOutcome.Applied)
            ]);
        foreach (var table in new[] { "elarion_push_subscriptions", "elarion_vapid_keys" })
            (await ScalarAsync(connectionString,
                    $"SELECT count(*) FROM information_schema.tables WHERE table_schema = 'public' AND table_name = '{table}'"))
                .Should().Be(1L, table);
        foreach (var index in Indexes)
            (await ScalarAsync(connectionString, $"SELECT count(*) FROM pg_indexes WHERE indexname = '{index}'"))
                .Should().Be(1L, index);
        (await ScalarAsync(connectionString, "SELECT string_agg(version, ',') FROM elarion_webpush_schema_history"))
            .Should().Be("1");
        (await ScalarAsync(connectionString, "SELECT string_agg(version, ',') FROM elarion_webpush_keys_schema_history"))
            .Should().Be("1");
        (await ScalarAsync(connectionString, "SELECT count(*) FROM elarion_schema_history")).Should().Be(0L);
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
    public async Task TablesAnEfCoreModelCreated_AreTakenOver_WithTheirRows() {
        var connectionString = await CreateDatabaseAsync();
        var legacy = VapidKeys.Generate();
        // The tables as the EF Core mapping of the removed package created them (UseElarionWebPush, with its
        // defaults), with a subscription and a plaintext key pair from before protection existed.
        await using (var connection = new NpgsqlConnection(connectionString)) {
            await connection.OpenAsync(Ct);
            await using var command = new NpgsqlCommand(
                $"""
                 CREATE TABLE elarion_push_subscriptions (
                     id uuid NOT NULL, endpoint character varying(2048) NOT NULL, p256dh character varying(128) NOT NULL,
                     auth character varying(64) NOT NULL, user_id character varying(256) NOT NULL,
                     user_agent character varying(512), created_on_utc timestamp with time zone NOT NULL,
                     last_seen_on_utc timestamp with time zone NOT NULL,
                     CONSTRAINT "PK_elarion_push_subscriptions" PRIMARY KEY (id));
                 CREATE TABLE elarion_vapid_keys (
                     name character varying(64) NOT NULL, public_key character varying(128) NOT NULL,
                     private_key character varying(1024) NOT NULL, protection character varying(64),
                     created_on_utc timestamp with time zone NOT NULL,
                     CONSTRAINT "PK_elarion_vapid_keys" PRIMARY KEY (name));
                 CREATE UNIQUE INDEX "IX_elarion_push_subscriptions_endpoint" ON elarion_push_subscriptions (endpoint);
                 CREATE INDEX "IX_elarion_push_subscriptions_user_id" ON elarion_push_subscriptions (user_id);
                 INSERT INTO elarion_push_subscriptions (id, endpoint, p256dh, auth, user_id, user_agent, created_on_utc, last_seen_on_utc)
                     VALUES ('0190f0f0-0000-7000-8000-000000000001', 'https://push.example/legacy', 'p256dh', 'auth',
                             'legacy-user', NULL, now(), now());
                 INSERT INTO elarion_vapid_keys (name, public_key, private_key, protection, created_on_utc)
                     VALUES ('default', '{legacy.PublicKey}', '{legacy.PrivateKey}', NULL, now());
                 """, connection);
            await command.ExecuteNonQueryAsync(Ct);
        }

        await using var host = BuildHost(connectionString);
        var applied = WebPushSteps.In(await host.GetRequiredService<IMigrationRunner>().MigrateAsync(Ct));

        applied.Should().HaveCount(2, "the subscriptions and the key pair are a stream each");
        foreach (var index in Indexes)
            (await ScalarAsync(connectionString, $"SELECT count(*) FROM pg_indexes WHERE indexname = '{index}'"))
                .Should().Be(1L, "the index exists once, not twice");

        // The stores work on the rows they took over.
        await using var scope = host.CreateAsyncScope();
        (await scope.ServiceProvider.GetRequiredService<IPushSubscriptionStore>().ListByUsersAsync(["legacy-user"], Ct))
            .Should().ContainSingle().Which.Endpoint.Should().Be("https://push.example/legacy");
        (await host.GetRequiredService<IVapidKeyProvider>().GetAsync(Ct)).Should().Be(legacy);
    }
}

/// <summary>
/// The Web Push stores' migration stream on SQLite (ADR-0145): the stores keep their tables on SQLite too, so the same
/// version 1 creates them there, and takes over the tables an EF Core model created on SQLite.
/// </summary>
public sealed class SqliteWebPushMigrationStreamTests(SqliteMigrationsFixture fixture)
    : IClassFixture<SqliteMigrationsFixture> {
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static ServiceProvider BuildHost(string connectionString) {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddElarionSqlite(connectionString);
        services.AddElarionMigrations(options => options.ApplyOnStartup = false);
        services.AddSingleton<ISettingValueProtector>(
            new DataProtectionSettingValueProtector(new EphemeralDataProtectionProvider()));
        services.AddElarionSqlWebPush(options => options.Subject = "mailto:ops@example.com");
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
    public async Task FreshDatabase_CreatesTheTablesAndIndexes_AndRecordsVersion1InItsOwnHistory() {
        var connectionString = fixture.CreateConnectionString();
        await using var host = BuildHost(connectionString);

        var applied = WebPushSteps.In(await host.GetRequiredService<IMigrationRunner>().MigrateAsync(Ct));

        applied.Select(result => (result.Step.Stream, result.Step.Version, result.Outcome))
            .Should().BeEquivalentTo([
                ("Elarion.WebPush", "1", MigrationOutcome.Applied), ("Elarion.WebPush.Keys", "1", MigrationOutcome.Applied)
            ]);
        (await ScalarAsync(connectionString,
                "SELECT count(*) FROM sqlite_master WHERE type = 'table' AND name IN ('elarion_push_subscriptions', 'elarion_vapid_keys')"))
            .Should().Be(2L);
        (await ScalarAsync(connectionString,
                "SELECT count(*) FROM sqlite_master WHERE type = 'index' AND name IN ('IX_elarion_push_subscriptions_endpoint', 'IX_elarion_push_subscriptions_user_id')"))
            .Should().Be(2L);
        (await ScalarAsync(connectionString, "SELECT group_concat(version) FROM elarion_webpush_schema_history"))
            .Should().Be("1");
        (await ScalarAsync(connectionString, "SELECT group_concat(version) FROM elarion_webpush_keys_schema_history"))
            .Should().Be("1");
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
    public async Task TablesAnEfCoreModelCreated_AreTakenOver_WithTheirRows() {
        var connectionString = fixture.CreateConnectionString();
        var legacy = VapidKeys.Generate();
        // The tables as the EF Core mapping of the removed package created them on SQLite, with rows in the forms its
        // provider wrote (an upper-case text id, text timestamps).
        await using (var connection = new SqliteConnection(connectionString)) {
            await connection.OpenAsync(Ct);
            await using var command = connection.CreateCommand();
            command.CommandText =
                $"""
                 CREATE TABLE "elarion_push_subscriptions" (
                     "id" TEXT NOT NULL CONSTRAINT "PK_elarion_push_subscriptions" PRIMARY KEY, "endpoint" TEXT NOT NULL,
                     "p256dh" TEXT NOT NULL, "auth" TEXT NOT NULL, "user_id" TEXT NOT NULL, "user_agent" TEXT NULL,
                     "created_on_utc" TEXT NOT NULL, "last_seen_on_utc" TEXT NOT NULL);
                 CREATE TABLE "elarion_vapid_keys" (
                     "name" TEXT NOT NULL CONSTRAINT "PK_elarion_vapid_keys" PRIMARY KEY, "public_key" TEXT NOT NULL,
                     "private_key" TEXT NOT NULL, "protection" TEXT NULL, "created_on_utc" TEXT NOT NULL);
                 CREATE UNIQUE INDEX "IX_elarion_push_subscriptions_endpoint" ON "elarion_push_subscriptions" ("endpoint");
                 CREATE INDEX "IX_elarion_push_subscriptions_user_id" ON "elarion_push_subscriptions" ("user_id");
                 INSERT INTO elarion_push_subscriptions VALUES ('0190F0F0-0000-7000-8000-000000000001',
                     'https://push.example/legacy', 'p256dh', 'auth', 'legacy-user', NULL,
                     '2026-01-01 10:00:00+00:00', '2026-01-02 10:00:00.5+00:00');
                 INSERT INTO elarion_vapid_keys VALUES ('default', '{legacy.PublicKey}', '{legacy.PrivateKey}', NULL,
                     '2026-01-01 10:00:00+00:00');
                 """;
            await command.ExecuteNonQueryAsync(Ct);
        }

        await using var host = BuildHost(connectionString);
        var applied = WebPushSteps.In(await host.GetRequiredService<IMigrationRunner>().MigrateAsync(Ct));

        applied.Should().HaveCount(2, "the subscriptions and the key pair are a stream each");
        await using var scope = host.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<IPushSubscriptionStore>();
        var taken = (await store.ListByUsersAsync(["legacy-user"], Ct)).Should().ContainSingle().Subject;
        taken.LastSeenAt.Should().Be(new DateTimeOffset(2026, 1, 2, 10, 0, 0, 500, TimeSpan.Zero));
        // A re-subscribe of the same browser updates the row it took over instead of adding a second one.
        (await store.UpsertAsync(taken with { LastSeenAt = DateTimeOffset.UtcNow }, Ct)).Should().BeTrue();
        (await ScalarAsync(connectionString, "SELECT count(*) FROM elarion_push_subscriptions")).Should().Be(1L);
        (await host.GetRequiredService<IVapidKeyProvider>().GetAsync(Ct)).Should().Be(legacy);
    }
}

file static class WebPushSteps {
    /// <summary>The steps of the streams of Web Push, without those of the queues, which a push is a message of.</summary>
    public static List<MigrationStepResult> In(IReadOnlyList<MigrationStepResult> applied) {
        return [.. applied.Where(static result => result.Step.Stream?.StartsWith("Elarion.WebPush", StringComparison.Ordinal) == true)];
    }
}
