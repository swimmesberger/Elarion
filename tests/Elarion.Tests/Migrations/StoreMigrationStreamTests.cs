using AwesomeAssertions;
using Elarion.Abstractions.Idempotency;
using Elarion.Abstractions.MultiTenancy;
using Elarion.Idempotency.PostgreSql;
using Elarion.Jobs.Migrations;
using Elarion.Migrations;
using Elarion.Sql.PostgreSql;
using Elarion.Sql.Sqlite;
using Elarion.Sql.Tenancy;
using Elarion.Tests.Jobs;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

namespace Elarion.Tests.Migrations;

/// <summary>
/// The migration streams of the framework stores written on the SQL session (ADR-0143, ADR-0145) on PostgreSQL: each
/// store's table is version 1 of a stream of its own, recorded in a history of its own; a database whose EF Core
/// model created the tables keeps them and their rows. Docker-gated; each test gets a database of its own.
/// </summary>
[Trait("Category", "Integration")]
public sealed class PostgreSqlStoreMigrationStreamTests(PostgreSqlMigrationsFixture fixture)
    : IClassFixture<PostgreSqlMigrationsFixture> {
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly (string Stream, string History, string Table, string Versions)[] Stores = [
        ("Elarion.Auditing", "elarion_audit_schema_history", "elarion_audit_log", "1,2,3,4"),
        ("Elarion.Idempotency", "elarion_idempotency_schema_history", "elarion_idempotency_keys", "1")
    ];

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
        services.AddElarionPostgreSqlIdempotency();
        return services.BuildServiceProvider();
    }

    private static async Task<T> ScalarAsync<T>(string connectionString, string sql) {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(Ct);
        await using var command = new NpgsqlCommand(sql, connection);
        return (T)(await command.ExecuteScalarAsync(Ct))!;
    }

    private static async Task ExecuteAsync(string connectionString, string sql) {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(Ct);
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync(Ct);
    }

    [Fact]
    public async Task FreshDatabase_EachStoreStream_CreatesItsTable_AndRecordsItsVersionsInItsOwnHistory() {
        var connectionString = await CreateDatabaseAsync();
        await using var host = BuildHost(connectionString);

        var applied = await host.GetRequiredService<IMigrationRunner>().MigrateAsync(Ct);

        applied.Select(result => (result.Step.Stream, result.Step.Version, result.Outcome)).Should().BeEquivalentTo([
            ("Elarion.Auditing", "1", MigrationOutcome.Applied),
            ("Elarion.Auditing", "2", MigrationOutcome.Applied),
            ("Elarion.Auditing", "3", MigrationOutcome.Applied),
            ("Elarion.Auditing", "4", MigrationOutcome.Applied),
            ("Elarion.Idempotency", "1", MigrationOutcome.Applied)
        ]);
        foreach (var (_, history, table, versions) in Stores) {
            (await ScalarAsync<long>(connectionString,
                    $"SELECT count(*) FROM information_schema.tables WHERE table_schema = 'public' AND table_name = '{table}'"))
                .Should().Be(1, table);
            (await ScalarAsync<string>(connectionString, $"SELECT string_agg(version, ',' ORDER BY version) FROM {history}"))
                .Should().Be(versions, history);
        }

        // The application's own history records none of the store steps.
        (await ScalarAsync<long>(connectionString, "SELECT count(*) FROM elarion_schema_history")).Should().Be(0);
    }

    // The job store's two streams (spec 0070, FR-009): under a store per tenant the jobs of the whole application are kept
    // in the catalog, with tables of their own, so the database commands can run both sets of steps on one database.
    private static readonly string[] JobTables = [
        "elarion_jobs", "elarion_job_schedules", "elarion_job_once"
    ];

    private static readonly string[] CatalogJobTables = [
        "elarion_catalog_jobs", "elarion_catalog_job_schedules", "elarion_catalog_job_once"
    ];

    [Fact]
    public async Task Spec0070_FR009_OnOneDatabase_BothJobStreamsRun_EachWithTablesOfItsOwn() {
        var connectionString = await CreateDatabaseAsync();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddElarionTenantStores(PostgreSqlTenantStores.On(connectionString));
        services.AddElarionMigrations(options => options.ApplyOnStartup = false);
        services.AddElarionQueues(configure: static options => options.RunWorker = false).AddElarionJobs();
        // As the database commands build a throwaway database: the whole plan on one database.
        OneDatabaseRegistration.ApplyAll(services);
        await using var host = services.BuildServiceProvider();

        var applied = await host.GetRequiredService<IMigrationRunner>().MigrateAsync(Ct);

        applied.Where(static result => result.Step.Stream?.StartsWith("Elarion.Jobs", StringComparison.Ordinal) == true)
            .Select(static result => (result.Step.Stream, result.Step.Version, result.Outcome))
            .Should().BeEquivalentTo([
                ("Elarion.Jobs", "1", MigrationOutcome.Applied),
                ("Elarion.Jobs", "2", MigrationOutcome.Applied),
                ("Elarion.Jobs", "3", MigrationOutcome.Applied),
                ("Elarion.Jobs.Catalog", "1", MigrationOutcome.Applied),
                ("Elarion.Jobs.Catalog", "2", MigrationOutcome.Applied),
                ("Elarion.Jobs.Catalog", "3", MigrationOutcome.Applied)
            ]);
        foreach (var table in JobTables.Concat(CatalogJobTables))
            (await ScalarAsync<long>(connectionString,
                    $"SELECT count(*) FROM information_schema.tables WHERE table_schema = 'public' AND table_name = '{table}'"))
                .Should().Be(1, table);
        (await ScalarAsync<string>(connectionString,
                "SELECT string_agg(version, ',' ORDER BY version) FROM elarion_catalog_jobs_schema_history"))
            .Should().Be("1,2,3");
        // Spec 0082: the progress and the saved state of a job, on the jobs of both kinds of store.
        foreach (var table in new[] { "elarion_jobs", "elarion_catalog_jobs" })
            (await ScalarAsync<long>(connectionString,
                    "SELECT count(*) FROM information_schema.columns WHERE table_schema = 'public' "
                    + $"AND table_name = '{table}' AND is_nullable = 'YES' "
                    + "AND column_name IN ('progress_percent', 'progress_text', 'progress_on_utc', 'saved_state')"))
                .Should().Be(4, table);
    }

    [Fact]
    public async Task Spec0165_FR016_AStoreOfVersion1_GetsTheColumns_AndItsRowsAreNotRewritten() {
        var connectionString = await CreateDatabaseAsync();
        await MigrateAsync(static services => {
            services.AddElarionMigrationStream(JobsMigrations.Stream);
            services.AddCodeMigration<JobTablesMigration>();
        });
        var parent = Guid.CreateVersion7();
        await ExecuteAsync(connectionString,
            $"""
             INSERT INTO elarion_jobs (id, name, queue, command, state, enqueued_on_utc, parent_id)
             VALUES (gen_random_uuid(), 'step', 'default', '', 'failed', now(), '{parent}'),
                    (gen_random_uuid(), 'plain', 'default', '', 'failed', now(), NULL)
             """);

        const string rows = "SELECT string_agg(name || ' ' || ctid::text || ' ' || xmin::text, ', ' ORDER BY name) FROM elarion_jobs";
        var before = await ScalarAsync<string>(connectionString, rows);

        await MigrateAsync(static services =>
            services.AddElarionQueues(configure: static options => options.RunWorker = false).AddElarionJobs());

        (await ScalarAsync<string>(connectionString,
                "SELECT string_agg(name || ':' || coalesce(parent_resource, '-') || ':' || coalesce(trace_id::text, '-'), ' ' ORDER BY name) FROM elarion_jobs"))
            .Should().Be("plain:-:- step:-:-");
        (await ScalarAsync<string>(connectionString, rows))
            .Should().Be(before, "the lock of the ALTER TABLE is not held for as long as the rows take");

        async Task MigrateAsync(Action<IServiceCollection> stores) {
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddElarionPostgreSql(connectionString);
            services.AddElarionMigrations(options => options.ApplyOnStartup = false);
            stores(services);
            await using var host = services.BuildServiceProvider();
            await host.GetRequiredService<IMigrationRunner>().MigrateAsync(Ct);
        }
    }

    [Fact]
    public async Task Spec0070_FR009_UnderAStorePerTenant_TheCatalogGetsTheJobTablesOfTheApplicationsOwnStore() {
        var catalog = await CreateDatabaseAsync();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<ITenantResolver, NoTenantResolver>();
        services.AddElarionTenantStores(PostgreSqlTenantStores.On(catalog));
        services.AddElarionMigrations(options => options.ApplyOnStartup = false);
        services.AddElarionQueues(configure: static options => options.RunWorker = false).AddElarionJobs();
        await using var host = services.BuildServiceProvider();

        await host.GetRequiredService<IMigrationRunner>().MigrateAsync(Ct);
        var tenant = await host.GetRequiredService<ITenantStores>().ProvisionAsync("acme", cancellationToken: Ct);
        var store = new NpgsqlConnectionStringBuilder(catalog) { Database = tenant.Location }.ConnectionString;

        foreach (var table in CatalogJobTables) {
            (await TableCountAsync(catalog, table)).Should().Be(1, table);
            (await TableCountAsync(store, table)).Should().Be(0, table);
        }

        foreach (var table in JobTables) {
            (await TableCountAsync(catalog, table)).Should().Be(0, table);
            (await TableCountAsync(store, table)).Should().Be(1, table);
        }
    }

    [Fact]
    public async Task Spec0070_FR009_AHostWithOneDatabase_RegistersNoStreamOfTheApplicationsOwnJobStore() {
        var connectionString = await CreateDatabaseAsync();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddElarionPostgreSql(connectionString);
        services.AddElarionMigrations(options => options.ApplyOnStartup = false);
        services.AddElarionQueues(configure: static options => options.RunWorker = false).AddElarionJobs();
        await using var host = services.BuildServiceProvider();

        host.GetServices<MigrationStream>().Select(static stream => stream.Name).Should().Contain("Elarion.Jobs")
            .And.NotContain("Elarion.Jobs.Catalog");
        await host.GetRequiredService<IMigrationRunner>().MigrateAsync(Ct);
        (await TableCountAsync(connectionString, "elarion_catalog_jobs")).Should().Be(0);
    }

    private static Task<long> TableCountAsync(string connectionString, string table) {
        return ScalarAsync<long>(connectionString,
            $"SELECT count(*) FROM information_schema.tables WHERE table_schema = 'public' AND table_name = '{table}'");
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
        // The table as the EF Core mapping of the removed package created it ([GenerateElarionIdempotencyKeys] with its
        // defaults), with a row.
        await ExecuteAsync(connectionString,
            """
            CREATE TABLE elarion_idempotency_keys (
                operation character varying(256) NOT NULL, scope character varying(32) NOT NULL,
                owner character varying(128) NOT NULL, key character varying(256) NOT NULL,
                fingerprint character varying(128) NOT NULL, completed boolean NOT NULL, is_failure boolean NOT NULL,
                payload text, created_on_utc timestamp with time zone NOT NULL,
                completed_on_utc timestamp with time zone, expires_on_utc timestamp with time zone,
                version integer NOT NULL,
                CONSTRAINT "PK_elarion_idempotency_keys" PRIMARY KEY (operation, scope, owner, key));
            INSERT INTO elarion_idempotency_keys (operation, scope, owner, key, fingerprint, completed, is_failure, payload,
                                                  created_on_utc, completed_on_utc, version)
                VALUES ('Legacy.Operation', 'global', '', 'legacy-key', '', true, false, '"ok"', now(), now(), 2);
            """);

        await using var host = BuildHost(connectionString);
        var applied = await host.GetRequiredService<IMigrationRunner>().MigrateAsync(Ct);

        applied.Should().HaveCount(5);
        (await ScalarAsync<long>(connectionString, "SELECT count(*) FROM elarion_idempotency_keys")).Should().Be(1);
        foreach (var (_, history, _, versions) in Stores)
            (await ScalarAsync<string>(connectionString, $"SELECT string_agg(version, ',' ORDER BY version) FROM {history}"))
                .Should().Be(versions, history);

        // The store works on the row it took over.
        await using var scope = host.CreateAsyncScope();
        var replay = await scope.ServiceProvider.GetRequiredService<IIdempotencyStore>().TryBeginAsync(
            new IdempotencyStoreKey("Legacy.Operation", IdempotencyScope.Global, "", "legacy-key"), "",
            IdempotencyConflictBehavior.Conflict, Ct);
        replay.Status.Should().Be(IdempotencyBeginStatus.Replay);
        replay.Payload.Should().Be("\"ok\"");
    }
}

/// <summary>
/// The framework stores written on the SQL session keep their tables on PostgreSQL only: on SQLite, the store's
/// migration step refuses at the host's first start with a message naming the store, instead of the store failing on
/// its first claim (ADR-0145).
/// </summary>
public sealed class SqliteStoreMigrationStreamTests(SqliteMigrationsFixture fixture)
    : IClassFixture<SqliteMigrationsFixture> {
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static TheoryData<string, string> StoreRegistrations => new() {
        { "auditing", "The Elarion audit trail" },
        { "idempotency", "The Elarion idempotency store" }
    };

    [Fact]
    public async Task Spec0070_FR009_OnOneDatabase_BothJobStreamsRun_EachWithTablesOfItsOwn() {
        var catalog = fixture.CreateConnectionString();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddElarionTenantStores(SqliteTenantStores.In(catalog,
            Path.Combine(Path.GetTempPath(), "elarion_job_streams_" + Guid.CreateVersion7().ToString("N"))));
        services.AddElarionMigrations(options => options.ApplyOnStartup = false);
        services.AddElarionQueues(configure: static options => options.RunWorker = false).AddElarionJobs();
        OneDatabaseRegistration.ApplyAll(services);
        await using var host = services.BuildServiceProvider();

        var applied = await host.GetRequiredService<IMigrationRunner>().MigrateAsync(Ct);

        applied.Where(static result => result.Step.Stream?.StartsWith("Elarion.Jobs", StringComparison.Ordinal) == true)
            .Select(static result => (result.Step.Stream, result.Step.Version))
            .Should().BeEquivalentTo([
                ("Elarion.Jobs", "1"), ("Elarion.Jobs", "2"), ("Elarion.Jobs", "3"),
                ("Elarion.Jobs.Catalog", "1"), ("Elarion.Jobs.Catalog", "2"), ("Elarion.Jobs.Catalog", "3")
            ]);
        await using var connection = new SqliteConnection(catalog);
        await connection.OpenAsync(Ct);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT name FROM sqlite_master WHERE type IN ('table', 'trigger') AND name LIKE 'elarion_%' OR name LIKE 'tr_elarion_%'";
        var names = new List<string>();
        await using (var reader = await command.ExecuteReaderAsync(Ct))
            while (await reader.ReadAsync(Ct))
                names.Add(reader.GetString(0));

        names.Should().Contain([
            "elarion_jobs", "elarion_job_schedules", "elarion_job_once", "elarion_catalog_jobs", "elarion_catalog_job_schedules",
            "elarion_catalog_job_once", "tr_elarion_jobs_delete_once",
            "tr_elarion_catalog_jobs_delete_once"
        ]);

        // Spec 0082: the progress and the saved state of a job, on the jobs of both kinds of store.
        foreach (var table in new[] { "elarion_jobs", "elarion_catalog_jobs" }) {
            await using var columns = connection.CreateCommand();
            columns.CommandText = $"SELECT name FROM pragma_table_info('{table}')";
            var found = new List<string>();
            await using (var reader = await columns.ExecuteReaderAsync(Ct))
                while (await reader.ReadAsync(Ct))
                    found.Add(reader.GetString(0));

            found.Should().Contain(["progress_percent", "progress_text", "progress_on_utc", "saved_state"], table);
            // ADR-0275: what a package built on jobs enqueued a job for.
            found.Should().Contain("parent_id", table);
        }
    }

    [Theory]
    [MemberData(nameof(StoreRegistrations))]
    public async Task StoreStep_OnSqlite_RefusesWithAMessageNamingTheStore(string store, string name) {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddElarionSqlite(fixture.CreateConnectionString());
        services.AddElarionMigrations(options => options.ApplyOnStartup = false);
        _ = store switch {
            "auditing" => services.AddElarionPostgreSqlAuditing(),
            _ => services.AddElarionPostgreSqlIdempotency()
        };
        await using var host = services.BuildServiceProvider();

        var migrate = () => host.GetRequiredService<IMigrationRunner>().MigrateAsync(Ct);

        var failure = await migrate.Should().ThrowAsync<MigrationExecutionException>();
        failure.Which.InnerException.Should().BeOfType<NotSupportedException>()
            .Which.Message.Should().StartWith(name).And.Contain("PostgreSQL");
    }
}
