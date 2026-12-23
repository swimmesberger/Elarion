using System.Security.Cryptography;
using AwesomeAssertions;
using Elarion.Abstractions.Pipeline;
using Elarion.Blobs;
using Elarion.Blobs.PostgreSql;
using Elarion.Blobs.PostgreSql.Migrations.Blobs;
using Elarion.Blobs.PostgreSql.Migrations.StagedUploads;
using Elarion.Tests.Blobs;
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
/// tables keeps them, and the stores serve the rows. Version 2 of both turns the content into rows (ADR-0254) without
/// copying what was stored. Docker-gated; each test gets a database of its own.
/// </summary>
[Trait("Category", "Integration")]
public sealed class PostgreSqlBlobStoreMigrationStreamTests(PostgreSqlMigrationsFixture fixture)
    : IClassFixture<PostgreSqlMigrationsFixture> {
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // The names the removed EF Core mappings produced with their defaults (UseElarionBlobStorage,
    // UseElarionStagedUploads), which version 1 of the streams reproduces.
    // Version 2 of the blob stream adds the content rows' indexes; PK_blob_contents becomes the rows' own key.
    private static readonly string[] Indexes = [
        "PK_stored_blobs", "PK_blob_contents", "PK_staged_uploads", "IX_stored_blobs_container_name",
        "IX_stored_blobs_expires_at", "IX_staged_uploads_expires_at", "IX_blob_contents_blob_id_byte_offset",
        "IX_blob_contents_upload_id_byte_offset"
    ];

    private async Task<string> CreateDatabaseAsync() {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);
        return await fixture.CreateDatabaseAsync(Ct);
    }

    private static ServiceProvider BuildHost(string connectionString, int? contentRowSize = null) {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddElarionPostgreSql(connectionString);
        services.AddElarionMigrations(options => options.ApplyOnStartup = false);
        if (contentRowSize is int rowSize)
            services.AddElarionPostgreSqlBlobStore(options => options.ContentRowSize = rowSize);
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

        applied.Select(result => (result.Step.Stream, result.Step.Version, result.Outcome)).Should().Equal(
            ("Elarion.Blobs", "1", MigrationOutcome.Applied),
            ("Elarion.Blobs", "2", MigrationOutcome.Applied),
            ("Elarion.Blobs.StagedUploads", "1", MigrationOutcome.Applied),
            ("Elarion.Blobs.StagedUploads", "2", MigrationOutcome.Applied),
            ("Elarion.Blobs.StagedUploads", "3", MigrationOutcome.Applied));
        foreach (var table in new[] { "stored_blobs", "blob_contents", "staged_uploads" })
            (await ScalarAsync<long>(connectionString,
                    $"SELECT count(*) FROM information_schema.tables WHERE table_schema = 'public' AND table_name = '{table}'"))
                .Should().Be(1, table);
        foreach (var index in Indexes)
            (await ScalarAsync<long>(connectionString, $"SELECT count(*) FROM pg_indexes WHERE indexname = '{index}'"))
                .Should().Be(1, index);
        (await ScalarAsync<string>(connectionString,
                "SELECT string_agg(version, ',' ORDER BY version) FROM elarion_blobs_schema_history"))
            .Should().Be("1,2");
        (await ScalarAsync<string>(connectionString,
                "SELECT string_agg(version, ',' ORDER BY version) FROM elarion_staged_uploads_schema_history"))
            .Should().Be("1,2,3");
        // The content rows keep their bytes uncompressed and out of line.
        (await ScalarAsync<char>(connectionString,
                """
                SELECT attstorage FROM pg_attribute
                WHERE attrelid = 'blob_contents'::regclass AND attname = 'content'
                """))
            .Should().Be('e');
        (await ScalarAsync<long>(connectionString,
                "SELECT count(*) FROM information_schema.columns WHERE table_name = 'staged_uploads' AND column_name = 'data'"))
            .Should().Be(0);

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

        applied.Should().HaveCount(5);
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

    [Fact]
    public async Task Version2_KeepsStoredContentWhereItIs_AndTheStoresReadWriteAndResumeIt() {
        var connectionString = await CreateDatabaseAsync();
        await MigrateToVersion1Async(connectionString);

        // A blob large enough to live in the TOAST table, one PostgreSQL stored compressed there, a small one, and an
        // upload in progress.
        var compressed = new byte[400_000];
        PostgreSqlBlobContentRowsIntegrationTests.Random(20_000, 22).CopyTo(compressed, 200_000);
        var large = PostgreSqlBlobContentRowsIntegrationTests.Random(300_000, 21);
        await using (var connection = new NpgsqlConnection(connectionString)) {
            await connection.OpenAsync(Ct);
            await using var command = new NpgsqlCommand(
                """
                INSERT INTO stored_blobs (id, container, name, content_type, size, created_at, state, content_sha256)
                    VALUES ('legacy-large', 'legacy', 'large.bin', 'application/octet-stream', 300000, now(), 1, @sha),
                           ('legacy-compressed', 'legacy', 'compressed.bin', 'application/octet-stream', 400000, now(), 1,
                            NULL),
                           ('legacy-small', 'legacy', 'small.bin', 'application/octet-stream', 3, now(), 1, NULL);
                INSERT INTO blob_contents (blob_id, data)
                    VALUES ('legacy-large', @large), ('legacy-compressed', @compressed), ('legacy-small', '\x010203');
                INSERT INTO staged_uploads (id, container, name, length, upload_offset, content_type, expires_at,
                                            created_at, data)
                    VALUES ('legacy-upload', 'legacy', 'upload.bin', 5, 3, 'application/octet-stream',
                            now() + interval '1 day', now(), '\x0a0b0c');
                """, connection);
            command.Parameters.AddWithValue("large", large);
            command.Parameters.AddWithValue("compressed", compressed);
            command.Parameters.AddWithValue("sha", Convert.ToHexStringLower(SHA256.HashData(large)));
            await command.ExecuteNonQueryAsync(Ct);
        }

        const string toast = "SELECT reltoastrelid FROM pg_class WHERE relname = 'blob_contents'";
        var toastFile = await ScalarAsync<long>(connectionString, $"SELECT pg_relation_filenode(({toast}))::bigint");
        var toastSize = await ScalarAsync<long>(connectionString, $"SELECT pg_relation_size(({toast}))");
        toastSize.Should().BeGreaterThanOrEqualTo(large.Length);

        // Rows of 64 KiB from now on.
        await using var host = BuildHost(connectionString, 64 * 1024);
        (await host.GetRequiredService<IMigrationRunner>().MigrateAsync(Ct))
            .Select(result => (result.Step.Stream, result.Step.Version)).Should().Equal(
                ("Elarion.Blobs", "2"), ("Elarion.Blobs.StagedUploads", "2"),
                ("Elarion.Blobs.StagedUploads", "3"));

        // No content was copied: the TOAST table is the same file, no larger. The old values are rows at offset 0.
        (await ScalarAsync<long>(connectionString, $"SELECT pg_relation_filenode(({toast}))::bigint"))
            .Should().Be(toastFile);
        (await ScalarAsync<long>(connectionString, $"SELECT pg_relation_size(({toast}))")).Should().Be(toastSize);
        (await ScalarAsync<long>(connectionString,
                "SELECT count(*) FROM blob_contents WHERE blob_id IS NOT NULL AND byte_offset = 0"))
            .Should().Be(3);
        (await ScalarAsync<bool>(connectionString,
                "SELECT pg_column_size(content) < octet_length(content) FROM blob_contents WHERE blob_id = 'legacy-compressed'"))
            .Should().BeTrue();

        await using (var scope = host.CreateAsyncScope()) {
            var blobs = (PostgreSqlBlobStore)scope.ServiceProvider.GetRequiredService<IBlobStore>();
            var largeRef = new BlobRef { Value = "legacy-large" };
            (await blobs.ReadAllBytesAsync(largeRef, Ct)).Should().Equal(large);
            (await blobs.ReadAllBytesAsync(new BlobRef { Value = "legacy-small" }, Ct)).Should().Equal([1, 2, 3]);
            await using (var range = await blobs.OpenReadAsync(largeRef, new BlobReadOptions { Offset = 100_000, Length = 50_000 }, Ct)) {
                (await BlobTestContent.ReadAllAsync(range!, Ct)).Should().Equal(large[100_000..150_000]);
            }

            var compressedRef = new BlobRef { Value = "legacy-compressed" };
            (await blobs.ReadAllBytesAsync(compressedRef, Ct)).Should().Equal(compressed);
            await using (var range = await blobs.OpenReadAsync(compressedRef, new BlobReadOptions { Offset = 190_000, Length = 20_000 }, Ct)) {
                (await BlobTestContent.ReadAllAsync(range!, Ct)).Should().Equal(compressed[190_000..210_000]);
            }

            // Inside a transaction too.
            await using (var transaction = await scope.ServiceProvider.GetRequiredService<IUnitOfWork>()
                             .BeginAsync(UnitOfWorkOptions.Default, Ct)) {
                (await blobs.ReadAllBytesAsync(largeRef, Ct)).Should().Equal(large);
                (await blobs.ReadAllBytesAsync(compressedRef, Ct)).Should().Equal(compressed);
                await using (var range = await blobs.OpenReadAsync(compressedRef, new BlobReadOptions { Offset = 190_000, Length = 20_000 }, Ct)) {
                    (await BlobTestContent.ReadAllAsync(range!, Ct)).Should().Equal(compressed[190_000..210_000]);
                }

                await transaction.CommitAsync(Ct);
            }

            // Saved again, the blob is cut into rows.
            await blobs.SaveAsync(
                new BlobUploadRequest { Container = "legacy", Name = "large.bin", ContentType = "application/octet-stream" },
                new MemoryStream(large),
                Ct);
            (await ScalarAsync<long>(connectionString,
                    "SELECT count(*) FROM blob_contents WHERE blob_id = 'legacy-large'"))
                .Should().Be(5);
            (await blobs.ReadAllBytesAsync(largeRef, Ct)).Should().Equal(large);

            // The upload in progress resumes where it was and completes into a blob.
            var staging = scope.ServiceProvider.GetRequiredService<IStagedUploadStore>();
            (await staging.GetAsync("legacy-upload", Ct))!.Offset.Should().Be(3);
            await staging.AppendAsync("legacy-upload", 3, new MemoryStream([13, 14]), Ct);
            var completed = await staging.CompleteAsync("legacy-upload",
                new StagedUploadCompletion {
                    SessionExpiresAt = DateTimeOffset.UtcNow.AddHours(1), BlobExpiresAt = DateTimeOffset.UtcNow.AddHours(1)
                },
                Ct);
            (await blobs.ReadAllBytesAsync(completed.BlobRef!.Value, Ct)).Should().Equal([10, 11, 12, 13, 14]);
        }
    }

    [Fact]
    public async Task Version2_ReadsABlobStoredBefore_InPieces_InsideATransaction() {
        var connectionString = await CreateDatabaseAsync();
        await MigrateToVersion1Async(connectionString);
        var content = PostgreSqlBlobContentRowsIntegrationTests.Random(1024 * 1024, 23);
        await InsertVersion1BlobAsync(connectionString, "legacy-blob", content);
        await using var host = BuildHost(connectionString, 64 * 1024);
        await host.GetRequiredService<IMigrationRunner>().MigrateAsync(Ct);
        await using var scope = host.CreateAsyncScope();
        var blobs = scope.ServiceProvider.GetRequiredService<IBlobStore>();
        await using var transaction = await scope.ServiceProvider.GetRequiredService<IUnitOfWork>()
            .BeginAsync(UnitOfWorkOptions.Default, Ct);

        await using var download = await blobs.OpenReadAsync(new BlobRef { Value = "legacy-blob" }, Ct);
        var first = new byte[100_000];
        await download!.Content.ReadExactlyAsync(first, Ct);
        await blobs.DeleteAsync(new BlobRef { Value = "legacy-blob" }, Ct);

        // The old blob is one row, but only the two pieces that hold the first 100,000 bytes were fetched: the bytes
        // after them went with the blob.
        first.Should().Equal(content[..first.Length]);
        var rest = () => BlobTestContent.ReadAllAsync(download, Ct);
        (await rest.Should().ThrowAsync<IOException>()).Which.Message.Should().Contain("at byte 131072");
    }

    [Fact]
    public async Task Version2_MigratesTablesThatAPublicationPublishes() {
        var connectionString = await CreateDatabaseAsync();
        await MigrateToVersion1Async(connectionString);
        await InsertVersion1BlobAsync(connectionString, "legacy-blob", [1, 2, 3]);
        // PostgreSQL refuses an UPDATE on a published table that has no key to identify its rows by.
        await ExecuteAsync(connectionString, "CREATE PUBLICATION replicated FOR ALL TABLES");

        await using var host = BuildHost(connectionString);
        (await host.GetRequiredService<IMigrationRunner>().MigrateAsync(Ct)).Should().HaveCount(3);

        await using var scope = host.CreateAsyncScope();
        (await scope.ServiceProvider.GetRequiredService<IBlobStore>()
            .ReadAllBytesAsync(new BlobRef { Value = "legacy-blob" }, Ct)).Should().Equal([1, 2, 3]);
    }

    [Fact]
    public async Task Version2_MigratesTablesWhoseKeysANamingConventionNamed() {
        var connectionString = await CreateDatabaseAsync();
        // As an EF Core model with a snake_case naming convention named them.
        await ExecuteAsync(connectionString,
            """
            CREATE TABLE stored_blobs (id text NOT NULL, container text NOT NULL, name text NOT NULL,
                content_type text NOT NULL, size bigint NOT NULL, created_at timestamp with time zone NOT NULL,
                state integer NOT NULL, expires_at timestamp with time zone, owner_id text,
                content_sha256 character varying(64), CONSTRAINT pk_stored_blobs PRIMARY KEY (id));
            CREATE TABLE blob_contents (blob_id text NOT NULL, data bytea NOT NULL,
                CONSTRAINT pk_blob_contents PRIMARY KEY (blob_id),
                CONSTRAINT fk_blob_contents_stored_blobs_blob_id FOREIGN KEY (blob_id) REFERENCES stored_blobs (id)
                    ON DELETE CASCADE);
            CREATE UNIQUE INDEX ix_stored_blobs_container_name ON stored_blobs (container, name);
            """);
        await InsertVersion1BlobAsync(connectionString, "legacy-blob", [1, 2, 3]);

        await using var host = BuildHost(connectionString);
        (await host.GetRequiredService<IMigrationRunner>().MigrateAsync(Ct)).Should().HaveCount(5);

        await using var scope = host.CreateAsyncScope();
        var blobs = scope.ServiceProvider.GetRequiredService<IBlobStore>();
        (await blobs.ReadAllBytesAsync(new BlobRef { Value = "legacy-blob" }, Ct)).Should().Equal([1, 2, 3]);
        // A blob of several rows: the old key on blob_id is gone.
        var content = PostgreSqlBlobContentRowsIntegrationTests.Random(1_500_000, 24);
        var blobRef = await blobs.SaveAsync(BlobTestContent.NewRequest(), new MemoryStream(content), Ct);
        (await blobs.ReadAllBytesAsync(blobRef, Ct)).Should().Equal(content);
    }

    [Fact]
    public async Task Version3_KeepsUploadsInProgressAndCompletedOnes_AndLetsNewOnesOpenWithoutAPlace() {
        var connectionString = await CreateDatabaseAsync();
        await MigrateToVersion1Async(connectionString);
        await using (var versionTwo = BuildHost(connectionString)) {
            await versionTwo.GetRequiredService<IMigrationRunner>().MigrateAsync(Ct);
        }

        // Back to what the release before ADR-0258 left: version 2 of the stream and rows it wrote.
        await ExecuteAsync(connectionString,
            """
            DELETE FROM elarion_staged_uploads_schema_history WHERE version = '3';
            ALTER TABLE staged_uploads DROP COLUMN content_sha256, ALTER COLUMN container SET NOT NULL,
                ALTER COLUMN name SET NOT NULL;
            INSERT INTO stored_blobs (id, container, name, content_type, size, created_at, state)
                VALUES ('done-blob', 'legacy', 'done.bin', 'application/octet-stream', 0, now(), 1);
            INSERT INTO staged_uploads (id, container, name, length, upload_offset, content_type, expires_at, created_at,
                                        blob_id)
                VALUES ('open-upload', 'legacy', 'open.bin', 3, 3, 'application/octet-stream',
                        now() + interval '1 day', now(), NULL),
                       ('done-upload', 'legacy', 'done.bin', 0, 0, 'application/octet-stream',
                        now() + interval '1 day', now(), 'done-blob');
            INSERT INTO blob_contents (upload_id, byte_offset, content) VALUES ('open-upload', 0, '\x010203');
            """);

        await using var host = BuildHost(connectionString);
        (await host.GetRequiredService<IMigrationRunner>().MigrateAsync(Ct))
            .Select(result => (result.Step.Stream, result.Step.Version)).Should()
            .Equal(("Elarion.Blobs.StagedUploads", "3"));

        await using var scope = host.CreateAsyncScope();
        var staging = scope.ServiceProvider.GetRequiredService<IStagedUploadStore>();
        var blobs = scope.ServiceProvider.GetRequiredService<IBlobStore>();
        var completion = new StagedUploadCompletion { SessionExpiresAt = DateTimeOffset.UtcNow.AddHours(1) };
        var opened = await staging.CompleteAsync("open-upload", completion, Ct);
        (await blobs.ReadAllBytesAsync(opened.BlobRef!.Value, Ct)).Should().Equal([1, 2, 3]);
        (await blobs.GetMetadataAsync(opened.BlobRef.Value, Ct))!.Name.Should().Be("open.bin");
        (await staging.CompleteAsync("done-upload", completion, Ct)).BlobRef!.Value.Value.Should().Be("done-blob");

        var placeless = await staging.CreateAsync(
            new StagedUploadCreation {
                ContentType = "application/octet-stream", Length = 0, ExpiresAt = DateTimeOffset.UtcNow.AddHours(1)
            },
            Ct);
        (await staging.GetAsync(placeless.Id, Ct)).Should().NotBeNull();
        (await ScalarAsync<long>(connectionString,
                "SELECT count(*) FROM staged_uploads WHERE container IS NULL AND name IS NULL"))
            .Should().Be(1);
    }

    // What the release before ADR-0254 runs to read and to save content; a node of it may still be up when a new one
    // migrates the database.
    [Theory]
    [InlineData("SELECT data FROM blob_contents WHERE blob_id = 'large-blob'")]
    [InlineData("""
                INSERT INTO blob_contents (blob_id, data) VALUES ('large-blob', '\x01')
                ON CONFLICT (blob_id) DO UPDATE SET data = EXCLUDED.data
                """)]
    [InlineData("UPDATE staged_uploads SET data = data || '\\x01'::bytea WHERE id = 'none'")]
    public async Task Version2_ANodeOfTheReleaseBefore_FailsInsteadOfReadingOrWritingPartOfABlob(string statement) {
        var connectionString = await CreateDatabaseAsync();
        await using var host = BuildHost(connectionString);
        await host.GetRequiredService<IMigrationRunner>().MigrateAsync(Ct);
        await ExecuteAsync(connectionString,
            """
            INSERT INTO stored_blobs (id, container, name, content_type, size, created_at, state)
                VALUES ('large-blob', 'c', 'large.bin', 'application/octet-stream', 0, now(), 1);
            """);

        var run = () => ExecuteAsync(connectionString, statement);

        (await run.Should().ThrowAsync<PostgresException>()).Which.SqlState.Should().Be(PostgresErrorCodes.UndefinedColumn);
    }

    /// <summary>Applies version 1 of both streams alone, as a release before ADR-0254 left the database.</summary>
    private static async Task MigrateToVersion1Async(string connectionString) {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddElarionPostgreSql(connectionString);
        services.AddElarionMigrations(options => options.ApplyOnStartup = false);
        services.AddElarionMigrationStream(BlobMigrations.Stream);
        services.AddElarionMigrationStream(StagedUploadMigrations.Stream);
        services.AddCodeMigration<BlobTablesMigration>();
        services.AddCodeMigration<StagedUploadTableMigration>();
        await using var versionOne = services.BuildServiceProvider();
        (await versionOne.GetRequiredService<IMigrationRunner>().MigrateAsync(Ct)).Should().HaveCount(2);
    }

    /// <summary>Stores a blob the way a release before ADR-0254 did: its whole content in one value.</summary>
    private static async Task InsertVersion1BlobAsync(string connectionString, string id, byte[] content) {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(Ct);
        await using var command = new NpgsqlCommand(
            """
            INSERT INTO stored_blobs (id, container, name, content_type, size, created_at, state, content_sha256)
                VALUES (@id, 'legacy', @id, 'application/octet-stream', @size, now(), 1, @sha);
            INSERT INTO blob_contents (blob_id, data) VALUES (@id, @content);
            """, connection);
        command.Parameters.AddWithValue("id", id);
        command.Parameters.AddWithValue("size", (long)content.Length);
        command.Parameters.AddWithValue("sha", Convert.ToHexStringLower(SHA256.HashData(content)));
        command.Parameters.AddWithValue("content", content);
        await command.ExecuteNonQueryAsync(Ct);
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
            foreach (var blobStep in services.Where(descriptor =>
                             descriptor.ServiceType == typeof(ICodeMigration)
                             && descriptor.ImplementationType?.Namespace == typeof(BlobTablesMigration).Namespace)
                         .ToList())
                services.Remove(blobStep);
        }

        await using var host = services.BuildServiceProvider();

        var migrate = () => host.GetRequiredService<IMigrationRunner>().MigrateAsync(Ct);

        var failure = await migrate.Should().ThrowAsync<MigrationExecutionException>();
        failure.Which.InnerException.Should().BeOfType<NotSupportedException>()
            .Which.Message.Should().StartWith(name).And.Contain("PostgreSQL");
    }
}
