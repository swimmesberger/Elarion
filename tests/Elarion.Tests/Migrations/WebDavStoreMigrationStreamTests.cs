using System.Text;
using AwesomeAssertions;
using Elarion.Migrations;
using Elarion.Sql.PostgreSql;
using Elarion.Sql.Sqlite;
using Elarion.WebDav;
using Elarion.WebDav.PostgreSql;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

namespace Elarion.Tests.Migrations;

/// <summary>
/// The WebDAV collection store's migration stream on PostgreSQL (ADR-0143, ADR-0145): its three tables are version 1 of
/// <c>Elarion.WebDav</c>, recorded in <c>elarion_webdav_schema_history</c>; a database whose EF Core model created the
/// tables keeps them and their rows, and the store serves them. Docker-gated; each test gets a database of its own.
/// </summary>
[Trait("Category", "Integration")]
public sealed class PostgreSqlWebDavStoreMigrationStreamTests(PostgreSqlMigrationsFixture fixture)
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
        services.AddElarionPostgreSqlWebDav();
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
    public async Task FreshDatabase_CreatesTheThreeTables_AndRecordsVersion1InTheStoresOwnHistory() {
        var connectionString = await CreateDatabaseAsync();
        await using var host = BuildHost(connectionString);

        var applied = await host.GetRequiredService<IMigrationRunner>().MigrateAsync(Ct);

        applied.Select(result => (result.Step.Stream, result.Step.Version, result.Outcome))
            .Should().Equal(("Elarion.WebDav", "1", MigrationOutcome.Applied));
        (await ScalarAsync<string>(connectionString,
                "SELECT string_agg(table_name::text, ',' ORDER BY table_name) FROM information_schema.tables "
                + "WHERE table_schema = 'public' AND table_name LIKE 'elarion_dav_%'"))
            .Should().Be("elarion_dav_changes,elarion_dav_collections,elarion_dav_objects");
        (await ScalarAsync<string>(connectionString, "SELECT string_agg(version, ',') FROM elarion_webdav_schema_history"))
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
    public async Task TablesAnEfCoreModelCreated_AreTakenOver_WithTheirRows_AndTheStoreServesThem() {
        var connectionString = await CreateDatabaseAsync();
        var collectionId = new DavCollectionAddress("calendar", "shifts", "legacy").Id;
        var content = Encoding.UTF8.GetBytes("BEGIN:VCALENDAR");
        // The tables exactly as UseElarionDavStore() created them with its defaults (EF Core's generated script), with
        // a published object and its journal row.
        await ExecuteAsync(connectionString,
            $"""
             CREATE TABLE elarion_dav_collections (
                 id uuid NOT NULL, kind character varying(255) NOT NULL, source character varying(255) NOT NULL,
                 key character varying(255) NOT NULL, sync_seq bigint NOT NULL, low_water bigint NOT NULL,
                 CONSTRAINT "PK_elarion_dav_collections" PRIMARY KEY (id));
             CREATE TABLE elarion_dav_changes (
                 collection_id uuid NOT NULL, seq bigint NOT NULL, name character varying(255) NOT NULL,
                 op smallint NOT NULL, changed_at timestamp with time zone NOT NULL,
                 CONSTRAINT "PK_elarion_dav_changes" PRIMARY KEY (collection_id, seq),
                 CONSTRAINT "FK_elarion_dav_changes_elarion_dav_collections_collection_id" FOREIGN KEY (collection_id)
                     REFERENCES elarion_dav_collections (id) ON DELETE CASCADE);
             CREATE TABLE elarion_dav_objects (
                 collection_id uuid NOT NULL, name character varying(255) NOT NULL, uid character varying(1024) NOT NULL,
                 etag character varying(64) NOT NULL, content bytea NOT NULL, content_type character varying(255) NOT NULL,
                 range_start timestamp with time zone, range_end timestamp with time zone, size bigint NOT NULL,
                 CONSTRAINT "PK_elarion_dav_objects" PRIMARY KEY (collection_id, name),
                 CONSTRAINT "FK_elarion_dav_objects_elarion_dav_collections_collection_id" FOREIGN KEY (collection_id)
                     REFERENCES elarion_dav_collections (id) ON DELETE CASCADE);
             CREATE UNIQUE INDEX "IX_elarion_dav_collections_kind_source_key" ON elarion_dav_collections (kind, source, key);
             CREATE INDEX "IX_elarion_dav_objects_collection_id_range_start_range_end"
                 ON elarion_dav_objects (collection_id, range_start, range_end);
             CREATE UNIQUE INDEX "IX_elarion_dav_objects_collection_id_uid" ON elarion_dav_objects (collection_id, uid);
             INSERT INTO elarion_dav_collections (id, kind, source, key, sync_seq, low_water)
                 VALUES ('{collectionId}', 'calendar', 'shifts', 'legacy', 1, 0);
             INSERT INTO elarion_dav_objects (collection_id, name, uid, etag, content, content_type, size)
                 VALUES ('{collectionId}', 'legacy.ics', 'legacy', '{DavETag.Compute(content)}',
                         decode('{Convert.ToHexString(content)}', 'hex'), 'text/calendar', {content.Length});
             INSERT INTO elarion_dav_changes (collection_id, seq, name, op, changed_at)
                 VALUES ('{collectionId}', 1, 'legacy.ics', 1, now());
             """);

        await using var host = BuildHost(connectionString);
        (await host.GetRequiredService<IMigrationRunner>().MigrateAsync(Ct)).Should().ContainSingle();

        (await ScalarAsync<string>(connectionString, "SELECT string_agg(version, ',') FROM elarion_webdav_schema_history"))
            .Should().Be("1");
        // No index was duplicated: the takeover found every one under the name EF Core gave it.
        (await ScalarAsync<long>(connectionString, "SELECT count(*) FROM pg_indexes WHERE tablename LIKE 'elarion_dav_%'"))
            .Should().Be(6);

        await using var scope = host.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<IDavCollectionStore>();
        var changes = await store.GetChangesAsync(collectionId, 0, Ct);
        changes!.CurrentSeq.Should().Be(1);
        changes.Changes.Should().ContainSingle().Which.Name.Should().Be("legacy.ics");
        var stored = await store.GetObjectsAsync(collectionId, ["legacy.ics"], true, Ct).SingleAsync(Ct);
        stored.Content.ToArray().Should().Equal(content);

        var address = new DavCollectionAddress("calendar", "shifts", "legacy");
        var second = Encoding.UTF8.GetBytes("BEGIN:VCALENDAR\r\nX");
        (await store.PublishAsync(address, new DavObjectContent {
            Name = "second.ics", Uid = "second", Content = second, ContentType = "text/calendar", ETag = DavETag.Compute(second),
        }, Ct)).Should().Be(DavPublishOutcome.Added);
        (await store.GetStatesAsync([address], Ct))[0].SyncSeq.Should().Be(2, "the counter continues from the row it took over");
    }
}

/// <summary>
/// The WebDAV collection store keeps its tables on PostgreSQL only: on SQLite its migration step refuses at the host's
/// first start with a message naming the store (ADR-0145).
/// </summary>
public sealed class SqliteWebDavStoreMigrationStreamTests(SqliteMigrationsFixture fixture)
    : IClassFixture<SqliteMigrationsFixture> {
    [Fact]
    public async Task StoreStep_OnSqlite_RefusesWithAMessageNamingTheStore() {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddElarionSqlite(fixture.CreateConnectionString());
        services.AddElarionMigrations(options => options.ApplyOnStartup = false);
        services.AddElarionPostgreSqlWebDav();
        await using var host = services.BuildServiceProvider();

        var migrate = () => host.GetRequiredService<IMigrationRunner>().MigrateAsync(TestContext.Current.CancellationToken);

        var failure = await migrate.Should().ThrowAsync<MigrationExecutionException>();
        failure.Which.InnerException.Should().BeOfType<NotSupportedException>()
            .Which.Message.Should().StartWith("The Elarion WebDAV collection store").And.Contain("PostgreSQL");
    }
}
