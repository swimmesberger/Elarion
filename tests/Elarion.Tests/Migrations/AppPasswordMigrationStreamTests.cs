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
/// <c>Elarion.AppPasswords</c>, version 3 adds <c>elarion_service_accounts</c> (ADR-0256), version 4 the
/// holder (ADR-0266), recorded in a history of its own; a database whose EF Core model created the table keeps it and its
/// rows. Docker-gated; each test gets a database of its own.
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
                ("Elarion.AppPasswords", "2", MigrationOutcome.Applied),
                ("Elarion.AppPasswords", "3", MigrationOutcome.Applied),
                ("Elarion.AppPasswords", "4", MigrationOutcome.Applied),
                ("Elarion.AppPasswords", "5", MigrationOutcome.Applied),
                ("Elarion.AppPasswords", "6", MigrationOutcome.Applied));
        (await ScalarAsync<long>(connectionString,
                "SELECT count(*) FROM information_schema.tables WHERE table_name = 'elarion_app_passwords'"))
            .Should().Be(1);
        (await ScalarAsync<string>(connectionString,
                "SELECT string_agg(version, ',' ORDER BY version) FROM elarion_app_passwords_schema_history"))
            .Should().Be("1,2,3,4,5,6");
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
            .Should().Equal("1", "2", "3", "4", "5", "6");

        (await ScalarAsync<long>(connectionString, "SELECT count(*) FROM elarion_app_passwords")).Should().Be(1);
        // No second copy of an index the EF Core model created, and the ones versions 3 and 4 add.
        (await ScalarAsync<string>(connectionString,
                "SELECT string_agg(indexname, ',' ORDER BY indexname COLLATE \"C\") FROM pg_indexes "
                + "WHERE tablename = 'elarion_app_passwords'"))
            .Should().Be("IX_elarion_app_passwords_hash,IX_elarion_app_passwords_holder,"
                         + "IX_elarion_app_passwords_replaced_by_id,"
                         + "IX_elarion_app_passwords_service_account_id,IX_elarion_app_passwords_user_id,"
                         + "PK_elarion_app_passwords");

        var found = await host.GetRequiredService<IAppPasswordStore>().FindByHashAsync("legacy-hash", Ct);
        found.Should().NotBeNull();
        found!.UserId.Should().Be("legacy-user");
        found.ExpiresAt.Should().BeNull("version 2 (spec 0081) gives an existing password no expiry");
        (await ScalarAsync<int>(connectionString,
                "SELECT character_maximum_length FROM information_schema.columns "
                + "WHERE table_name = 'elarion_app_passwords' AND column_name = 'scope'"))
            .Should().Be(2000);
    }

    [Fact]
    public async Task Spec0094_FR030_ATableOfVersion2_KeepsItsAppPasswordsValid_AsAPersons() {
        var connectionString = await CreateDatabaseAsync();
        const string secret = "elap_c3RvcmVkLWJ5LWFuLWVhcmxpZXItdmVyc2lvbi1vZi1pdA";
        await using (var connection = new NpgsqlConnection(connectionString)) {
            await connection.OpenAsync(Ct);
            await using var command = new NpgsqlCommand(
                """
                CREATE TABLE elarion_app_passwords (
                    id uuid NOT NULL, user_id character varying(256) NOT NULL, name character varying(200) NOT NULL,
                    scope character varying(2000) NOT NULL, hash character varying(64) NOT NULL,
                    created_at timestamp with time zone NOT NULL, last_used_at timestamp with time zone,
                    expires_at timestamp with time zone,
                    CONSTRAINT "PK_elarion_app_passwords" PRIMARY KEY (id));
                CREATE UNIQUE INDEX "IX_elarion_app_passwords_hash" ON elarion_app_passwords (hash);
                CREATE INDEX "IX_elarion_app_passwords_user_id" ON elarion_app_passwords (user_id);
                """, connection);
            await command.ExecuteNonQueryAsync(Ct);
            command.CommandText =
                """
                INSERT INTO elarion_app_passwords (id, user_id, name, scope, hash, created_at, expires_at) VALUES
                    ('0190f0f0-0000-7000-8000-000000000001', 'user-1', 'Phone', 'dav', $1, now() - interval '90 days', NULL),
                    ('0190f0f0-0000-7000-8000-000000000002', 'user-1', 'Script', 'api:ledger.read', 'other-hash',
                        now() - interval '1 day', now() + interval '30 days');
                """;
            command.Parameters.Add(new NpgsqlParameter { Value = AppPasswordSecrets.ComputeHash(secret) });
            await command.ExecuteNonQueryAsync(Ct);
        }

        await using var host = BuildHost(connectionString);
        await host.GetRequiredService<IMigrationRunner>().MigrateAsync(Ct);

        await using var scope = host.CreateAsyncScope();
        var appPasswords = scope.ServiceProvider.GetRequiredService<IAppPasswords>();
        var match = await appPasswords.VerifyAsync(secret, AppPasswordScope.Dav, Ct);
        match!.UserId.Should().Be("user-1");
        match.PrincipalKind.Should().Be(AppPasswordPrincipalKind.User);
        var listed = await appPasswords.ListAsync("user-1", Ct);
        listed.Select(static password => password.Name).Should().Equal("Phone", "Script");
        listed.Should().OnlyContain(static password => password.ReplacedAt == null && password.ReplacedById == null);
        listed[1].ExpiresAt.Should().NotBeNull();
        listed.Should().OnlyContain(static password => password.Holder == null, "version 4 (spec 0107, FR-014) names none");
        (await appPasswords.RotateAsync("user-1", listed[0].Id, cancellationToken: Ct)).IsSuccess.Should().BeTrue();
    }

    [Theory]
    [InlineData("'agent-session'", "NULL")]
    [InlineData("NULL", "'8f3a'")]
    public async Task Spec0107_FR001_TheTable_TakesAWholeHolder_OrNone(string holderKind, string holderId) {
        var connectionString = await CreateDatabaseAsync();
        await using var host = BuildHost(connectionString);
        await host.GetRequiredService<IMigrationRunner>().MigrateAsync(Ct);

        var half = () => ScalarAsync<int>(connectionString,
            "INSERT INTO elarion_app_passwords (id, user_id, name, scope, hash, created_at, holder_kind, holder_id) "
            + $"VALUES (gen_random_uuid(), 'user-1', 'x', 'dav', 'h', now(), {holderKind}, {holderId}) RETURNING 1");

        (await half.Should().ThrowAsync<PostgresException>()).Which.SqlState.Should().Be(PostgresErrorCodes.CheckViolation);
    }

    [Fact]
    public async Task Spec0094_FR003_TheTable_TakesOneOwner_NeitherNoneNorTwo() {
        var connectionString = await CreateDatabaseAsync();
        await using var host = BuildHost(connectionString);
        await host.GetRequiredService<IMigrationRunner>().MigrateAsync(Ct);
        await ScalarAsync<int>(connectionString,
            "INSERT INTO elarion_service_accounts (id, name, roles, created_at) "
            + "VALUES ('0190f0f0-0000-7000-8000-000000000009', 'build', '{}', now()) RETURNING 1");

        var none = () => Insert("NULL", "NULL");
        var both = () => Insert("'user-1'", "'0190f0f0-0000-7000-8000-000000000009'");

        (await none.Should().ThrowAsync<PostgresException>()).Which.SqlState.Should().Be(PostgresErrorCodes.CheckViolation);
        (await both.Should().ThrowAsync<PostgresException>()).Which.SqlState.Should().Be(PostgresErrorCodes.CheckViolation);

        Task<int> Insert(string userId, string serviceAccountId) {
            return ScalarAsync<int>(connectionString,
                "INSERT INTO elarion_app_passwords (id, user_id, service_account_id, name, scope, hash, created_at) "
                + $"VALUES (gen_random_uuid(), {userId}, {serviceAccountId}, 'x', 'dav', 'h', now()) RETURNING 1");
        }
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
