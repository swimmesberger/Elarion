using AwesomeAssertions;
using Elarion.Blobs;
using Elarion.Blobs.PostgreSql;
using Elarion.Blobs.PostgreSql.Migrations.Blobs;
using Elarion.Migrations;
using Elarion.Sql.PostgreSql;
using Elarion.Sql.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

namespace Elarion.Tests.Migrations;

/// <summary>
/// The migration streams of the PostgreSQL blob store and staged-upload store on the SQL session (ADR-0143, ADR-0145):
/// <c>Elarion.Blobs</c> creates <c>stored_blobs</c> and <c>blob_contents</c>, <c>Elarion.Blobs.StagedUploads</c>
/// creates <c>staged_uploads</c>, each recorded in a history of its own; a database whose EF Core model created the
/// tables keeps them, and the stores serve the rows. Docker-gated; each test gets a database of its own.
/// </summary>
[Trait("Category", "Integration")]
public sealed class PostgreSqlBlobStoreMigrationStreamTests(PostgreSqlMigrationsFixture fixture)
    : IClassFixture<PostgreSqlMigrationsFixture> {
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // The names the removed EF Core mappings produced with their defaults (UseElarionBlobStorage,
    // UseElarionStagedUploads), which version 1 of the streams reproduces.
    private static readonly string[] Indexes = [
        "PK_stored_blobs", "PK_blob_contents", "PK_staged_uploads", "IX_stored_blobs_container_name",
        "IX_stored_blobs_expires_at", "IX_staged_uploads_expires_at"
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
        services.AddElarionPostgreSqlStagedUploads();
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
    public async Task FreshDatabase_EachStream_CreatesItsTables_WithTheEfCoreNames_AndRecordsVersion1InItsOwnHistory() {
        var connectionString = await CreateDatabaseAsync();
        await using var host = BuildHost(connectionString);

        var applied = await host.GetRequiredService<IMigrationRunner>().MigrateAsync(Ct);

        applied.Select(result => (result.Step.Stream, result.Step.Version, result.Outcome)).Should().BeEquivalentTo([
            ("Elarion.Blobs", "1", MigrationOutcome.Applied),
            ("Elarion.Blobs.StagedUploads", "1", MigrationOutcome.Applied)
        ]);
        foreach (var table in new[] { "stored_blobs", "blob_contents", "staged_uploads" })
            (await ScalarAsync<long>(connectionString,
                    $"SELECT count(*) FROM information_schema.tables WHERE table_schema = 'public' AND table_name = '{table}'"))
                .Should().Be(1, table);
        foreach (var index in Indexes)
            (await ScalarAsync<long>(connectionString, $"SELECT count(*) FROM pg_indexes WHERE indexname = '{index}'"))
                .Should().Be(1, index);
        (await ScalarAsync<string>(connectionString, "SELECT string_agg(version, ',') FROM elarion_blobs_schema_history"))
            .Should().Be("1");
        (await ScalarAsync<string>(connectionString,
                "SELECT string_agg(version, ',') FROM elarion_staged_uploads_schema_history"))
            .Should().Be("1");

        // The application's own history records none of the store steps.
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
    public async Task TablesAnEfCoreModelCreated_AreTakenOver_AndTheStoresServeTheirRows() {
        var connectionString = await CreateDatabaseAsync();
        // The tables as the EF Core mappings of the removed model-builder calls created them (UseElarionBlobStorage,
        // UseElarionStagedUploads with their defaults), with a committed blob and an in-progress upload.
        await ExecuteAsync(connectionString,
            """
            CREATE TABLE staged_uploads (id text NOT NULL, container text NOT NULL, name text NOT NULL, length bigint,
                upload_offset bigint NOT NULL, content_type text NOT NULL, metadata text, owner_id text,
                expires_at timestamp with time zone NOT NULL, created_at timestamp with time zone NOT NULL,
                blob_id text, data bytea NOT NULL, CONSTRAINT "PK_staged_uploads" PRIMARY KEY (id));
            CREATE TABLE stored_blobs (id text NOT NULL, container text NOT NULL, name text NOT NULL,
                content_type text NOT NULL, size bigint NOT NULL, created_at timestamp with time zone NOT NULL,
                state integer NOT NULL, expires_at timestamp with time zone, owner_id text,
                content_sha256 character varying(64), CONSTRAINT "PK_stored_blobs" PRIMARY KEY (id));
            CREATE TABLE blob_contents (blob_id text NOT NULL, data bytea NOT NULL,
                CONSTRAINT "PK_blob_contents" PRIMARY KEY (blob_id),
                CONSTRAINT "FK_blob_contents_stored_blobs_blob_id" FOREIGN KEY (blob_id) REFERENCES stored_blobs (id)
                    ON DELETE CASCADE);
            CREATE INDEX "IX_staged_uploads_expires_at" ON staged_uploads (expires_at);
            CREATE UNIQUE INDEX "IX_stored_blobs_container_name" ON stored_blobs (container, name);
            CREATE INDEX "IX_stored_blobs_expires_at" ON stored_blobs (expires_at)
                WHERE state = 0 AND expires_at IS NOT NULL;
            INSERT INTO stored_blobs (id, container, name, content_type, size, created_at, state)
                VALUES ('legacy-blob', 'legacy', 'docs/report.txt', 'text/plain', 3, now(), 1);
            INSERT INTO blob_contents (blob_id, data) VALUES ('legacy-blob', '\x010203'::bytea);
            INSERT INTO staged_uploads (id, container, name, length, upload_offset, content_type, expires_at,
                                        created_at, data)
                VALUES ('legacy-upload', 'legacy', 'docs/upload.bin', 4, 2, 'application/octet-stream',
                        now() + interval '1 day', now(), '\x0a0b'::bytea);
            """);

        await using var host = BuildHost(connectionString);
        var applied = await host.GetRequiredService<IMigrationRunner>().MigrateAsync(Ct);

        applied.Should().HaveCount(2);
        (await ScalarAsync<long>(connectionString, "SELECT count(*) FROM stored_blobs")).Should().Be(1);
        (await ScalarAsync<long>(connectionString, "SELECT count(*) FROM staged_uploads")).Should().Be(1);
        foreach (var index in Indexes)
            (await ScalarAsync<long>(connectionString, $"SELECT count(*) FROM pg_indexes WHERE indexname = '{index}'"))
                .Should().Be(1, index);

        // The stores work on the rows they took over: the blob reads, lists and hashes; the upload resumes and
        // completes into a blob.
        await using var scope = host.CreateAsyncScope();
        var blobs = scope.ServiceProvider.GetRequiredService<IBlobStore>();
        var legacy = new BlobRef { Value = "legacy-blob" };
        (await blobs.ReadAllBytesAsync(legacy, Ct)).Should().Equal([1, 2, 3]);
        (await blobs.ListAsync(new BlobListRequest { Container = "legacy", Delimiter = "/" }, Ct))
            .Prefixes.Should().Equal("docs/");
        (await blobs.GetContentSha256Async(legacy, Ct))
            .Should().Be(Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData([1, 2, 3])));

        var staging = scope.ServiceProvider.GetRequiredService<IStagedUploadStore>();
        (await staging.GetAsync("legacy-upload", Ct))!.Offset.Should().Be(2);
        await staging.AppendAsync("legacy-upload", 2, new MemoryStream([12, 13]), Ct);
        var completed = await staging.CompleteAsync("legacy-upload",
            new StagedUploadCompletion {
                SessionExpiresAt = DateTimeOffset.UtcNow.AddHours(1), BlobExpiresAt = DateTimeOffset.UtcNow.AddHours(1)
            },
            Ct);
        (await blobs.ReadAllBytesAsync(completed.BlobRef!.Value, Ct)).Should().Equal([10, 11, 12, 13]);
    }
}

/// <summary>
/// The PostgreSQL blob and staged-upload stores keep their tables on PostgreSQL only: on SQLite, each stream's step
/// refuses at the host's first start with a message naming the store (ADR-0145).
/// </summary>
public sealed class SqliteBlobStoreMigrationStreamTests(SqliteMigrationsFixture fixture)
    : IClassFixture<SqliteMigrationsFixture> {
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static TheoryData<string, string> StoreRegistrations => new() {
        { "blobs", "The Elarion PostgreSQL blob store" },
        { "staged-uploads", "The Elarion PostgreSQL staged-upload store" }
    };

    [Theory]
    [MemberData(nameof(StoreRegistrations))]
    public async Task StoreStep_OnSqlite_RefusesWithAMessageNamingTheStore(string store, string name) {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddElarionSqlite(fixture.CreateConnectionString());
        services.AddElarionMigrations(options => options.ApplyOnStartup = false);
        if (store == "blobs") {
            services.AddElarionPostgreSqlBlobStore();
        }
        else {
            // The staged-upload stream alone, so its own step is the one that refuses.
            services.AddElarionPostgreSqlStagedUploads();
            services.Remove(services.Single(descriptor =>
                descriptor.ServiceType == typeof(ICodeMigration)
                && descriptor.ImplementationType == typeof(BlobTablesMigration)));
        }

        await using var host = services.BuildServiceProvider();

        var migrate = () => host.GetRequiredService<IMigrationRunner>().MigrateAsync(Ct);

        var failure = await migrate.Should().ThrowAsync<MigrationExecutionException>();
        failure.Which.InnerException.Should().BeOfType<NotSupportedException>()
            .Which.Message.Should().StartWith(name).And.Contain("PostgreSQL");
    }
}
