using AwesomeAssertions;
using Elarion.Abstractions.Auditing;
using Elarion.Auditing.PostgreSql;
using Elarion.Migrations;
using Elarion.Sql.PostgreSql;
using Elarion.Sql.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

namespace Elarion.Tests.Migrations;

/// <summary>
/// The audit trail's migration stream (ADR-0143, ADR-0145): <c>elarion_audit_log</c> is version 1 of
/// <c>Elarion.Auditing</c>, recorded in a history of its own; a database whose EF Core model created the table keeps it
/// and its records. Docker-gated; each test gets a database of its own.
/// </summary>
[Trait("Category", "Integration")]
public sealed class PostgreSqlAuditMigrationStreamTests(PostgreSqlMigrationsFixture fixture)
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
        services.AddElarionPostgreSqlAuditing();
        return services.BuildServiceProvider();
    }

    private static async Task<T> ScalarAsync<T>(string connectionString, string sql) {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(Ct);
        await using var command = new NpgsqlCommand(sql, connection);
        return (T)(await command.ExecuteScalarAsync(Ct))!;
    }

    [Fact]
    public async Task FreshDatabase_CreatesTheTable_AndRecordsEachVersionInItsOwnHistory() {
        var connectionString = await CreateDatabaseAsync();
        await using var host = BuildHost(connectionString);

        var applied = await host.GetRequiredService<IMigrationRunner>().MigrateAsync(Ct);

        applied.Select(result => (result.Step.Stream, result.Step.Version, result.Outcome))
            .Should().Equal(
                ("Elarion.Auditing", "1", MigrationOutcome.Applied),
                ("Elarion.Auditing", "2", MigrationOutcome.Applied),
                ("Elarion.Auditing", "3", MigrationOutcome.Applied),
                ("Elarion.Auditing", "4", MigrationOutcome.Applied));
        (await ScalarAsync<long>(connectionString,
                "SELECT count(*) FROM information_schema.tables WHERE table_name = 'elarion_audit_log'"))
            .Should().Be(1);
        // The key and the five search indexes.
        (await ScalarAsync<long>(connectionString,
                "SELECT count(*) FROM pg_indexes WHERE tablename = 'elarion_audit_log'"))
            .Should().Be(6);
        (await ScalarAsync<string>(connectionString,
                "SELECT string_agg(version, ',') FROM elarion_audit_schema_history"))
            .Should().Be("1,2,3,4");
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
    public async Task TheTableAnEfCoreModelCreated_IsTakenOver_WithItsRecords() {
        var connectionString = await CreateDatabaseAsync();
        // The table as UseElarionAuditing() created it with its defaults (EF Core's generated script), with a record.
        await using (var connection = new NpgsqlConnection(connectionString)) {
            await connection.OpenAsync(Ct);
            await using var command = new NpgsqlCommand(
                """
                CREATE TABLE elarion_audit_log (
                    id uuid NOT NULL, occurred_at_utc timestamp with time zone NOT NULL,
                    action character varying(256) NOT NULL, module character varying(128),
                    user_id character varying(128), resource_type character varying(128),
                    resource_id character varying(256), parent_resource_type character varying(128),
                    parent_resource_id character varying(256), outcome character varying(16) NOT NULL,
                    error_kind character varying(32), correlation_id character varying(64), changes text, details text,
                    CONSTRAINT "PK_elarion_audit_log" PRIMARY KEY (id));
                CREATE INDEX ix_elarion_audit_log_occurred ON elarion_audit_log (occurred_at_utc);
                CREATE INDEX ix_elarion_audit_log_parent
                    ON elarion_audit_log (parent_resource_type, parent_resource_id, occurred_at_utc);
                CREATE INDEX ix_elarion_audit_log_resource
                    ON elarion_audit_log (resource_type, resource_id, occurred_at_utc);
                CREATE INDEX ix_elarion_audit_log_user ON elarion_audit_log (user_id, occurred_at_utc);
                INSERT INTO elarion_audit_log (id, occurred_at_utc, action, outcome)
                    VALUES ('0196a000-0000-7000-8000-000000000001', now() - interval '1 hour', 'legacy.action',
                            'Succeeded');
                """, connection);
            await command.ExecuteNonQueryAsync(Ct);
        }

        // The legacy row is an hour old: the container's clock and the host's clock that stamps the next record may
        // differ by more than the time between the two inserts, and the order below must not depend on that.
        await using var host = BuildHost(connectionString);
        (await host.GetRequiredService<IMigrationRunner>().MigrateAsync(Ct)).Should().HaveCount(4);

        // No second copy of an index the EF Core model created, and the one that came later.
        (await ScalarAsync<long>(connectionString,
                "SELECT count(*) FROM pg_indexes WHERE tablename = 'elarion_audit_log'"))
            .Should().Be(6);
        await using (var scope = host.CreateAsyncScope()) {
            await scope.ServiceProvider.GetRequiredService<IAuditTrail>().RecordDetachedAsync(
                new AuditRecord {
                    Id = Guid.CreateVersion7(), OccurredAt = DateTimeOffset.UtcNow, Action = "current.action",
                    Outcome = AuditOutcome.Denied, ErrorKind = "Forbidden"
                }, Ct);
        }

        (await ScalarAsync<string>(connectionString,
                "SELECT string_agg(action, ',' ORDER BY occurred_at_utc) FROM elarion_audit_log"))
            .Should().Be("legacy.action,current.action");
    }

    [Fact]
    public async Task Spec0164_FR001_AnIndexBuildThatWasCutOff_IsBuiltAgainByTheNextRun() {
        var connectionString = await CreateDatabaseAsync();
        await using (var first = BuildHost(connectionString)) {
            await first.GetRequiredService<IMigrationRunner>().MigrateAsync(Ct);
        }

        // What a node that stopped while it built the first index leaves: an index that is not valid, and no history row.
        await using (var connection = new NpgsqlConnection(connectionString)) {
            await connection.OpenAsync(Ct);
            await using var command = new NpgsqlCommand(
                """
                DELETE FROM elarion_audit_schema_history WHERE version IN ('3', '4');
                DROP INDEX ix_elarion_audit_log_trace;
                ALTER TABLE elarion_audit_log ADD COLUMN tenant_id text;
                CREATE INDEX ix_elarion_audit_log_tenant ON elarion_audit_log (tenant_id, occurred_at_utc);
                UPDATE pg_index SET indisvalid = false WHERE indexrelid = 'ix_elarion_audit_log_tenant'::regclass;
                """, connection);
            await command.ExecuteNonQueryAsync(Ct);
        }

        await using var second = BuildHost(connectionString);
        (await second.GetRequiredService<IMigrationRunner>().MigrateAsync(Ct)).Should().HaveCount(2);

        (await ScalarAsync<long>(connectionString,
                """
                SELECT count(*) FROM pg_index WHERE indisvalid AND indexrelid = 'ix_elarion_audit_log_trace'::regclass
                """))
            .Should().Be(1);
        // The index on the tenant was built again as well, and went with its column.
        (await ScalarAsync<long>(connectionString,
                "SELECT count(*) FROM pg_indexes WHERE indexname = 'ix_elarion_audit_log_tenant'"))
            .Should().Be(0);
    }
}

/// <summary>The audit trail keeps its table on PostgreSQL only: on SQLite its step refuses, naming the store.</summary>
public sealed class SqliteAuditMigrationStreamTests(SqliteMigrationsFixture fixture)
    : IClassFixture<SqliteMigrationsFixture> {
    [Fact]
    public async Task TheStep_OnSqlite_RefusesWithAMessageNamingTheStore() {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddElarionSqlite(fixture.CreateConnectionString());
        services.AddElarionMigrations(options => options.ApplyOnStartup = false);
        services.AddElarionPostgreSqlAuditing();
        await using var host = services.BuildServiceProvider();

        var migrate = () => host.GetRequiredService<IMigrationRunner>().MigrateAsync(TestContext.Current.CancellationToken);

        var failure = await migrate.Should().ThrowAsync<MigrationExecutionException>();
        failure.Which.InnerException.Should().BeOfType<NotSupportedException>()
            .Which.Message.Should().StartWith("The Elarion audit trail").And.Contain("PostgreSQL");
    }
}
