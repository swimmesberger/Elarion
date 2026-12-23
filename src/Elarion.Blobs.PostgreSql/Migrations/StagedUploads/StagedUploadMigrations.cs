using Elarion.Blobs.PostgreSql.Migrations.Blobs;
using Elarion.Migrations;
using Elarion.Sql.Stores;

namespace Elarion.Blobs.PostgreSql.Migrations.StagedUploads;

/// <summary>
/// The staged-upload store's migration stream (ADR-0143, ADR-0145): the steps that create and change
/// <c>staged_uploads</c>, with a version sequence and a history of their own, <c>elarion_staged_uploads_schema_history</c>,
/// where the connection points. The table sits beside it, in the application's schema.
/// </summary>
internal static class StagedUploadMigrations {
    /// <summary>The store, as a migration step's refusal names it.</summary>
    public const string StoreName = "The Elarion PostgreSQL staged-upload store";

    /// <summary>The stream, registered once by <c>AddElarionPostgreSqlStagedUploads</c>.</summary>
    public static readonly MigrationStream Stream = new() {
        Name = "Elarion.Blobs.StagedUploads",
        HistoryTableName = "elarion_staged_uploads_schema_history",
        // Its steps change blob_contents, which the blob stream creates and shapes first.
        DependsOn = [BlobMigrations.Stream.Name],
        Scopes = [
            new MigrationStreamScope(typeof(StagedUploadMigrations).Assembly, typeof(StagedUploadMigrations).Namespace)
        ]
    };
}

/// <summary>
/// Version 1 of the staged-upload stream: creates <c>staged_uploads</c> and its expiry index, each only when it is
/// missing. A database whose EF Core model held the table (<c>UseElarionStagedUploads</c>,
/// <c>[GenerateElarionStagedUploads]</c> before ADR-0145) keeps it and every session in it: the columns, key and index
/// names are the ones that mapping produced with its defaults.
/// </summary>
internal sealed class StagedUploadTableMigration : ICodeMigration {
    /// <inheritdoc />
    public string Version => "1";

    /// <inheritdoc />
    public string Description => "Create the staged-upload table";

    /// <inheritdoc />
    public Task ExecuteAsync(MigrationStepContext context, CancellationToken cancellationToken) {
        ArgumentNullException.ThrowIfNull(context);
        StoreDatabase.ThrowUnlessPostgreSql(context.Connection, StagedUploadMigrations.StoreName, BlobMigrations.Reason);
        return context.ExecuteSqlAsync(
            """
            CREATE TABLE IF NOT EXISTS staged_uploads (
                id text NOT NULL,
                container text NOT NULL,
                name text NOT NULL,
                length bigint,
                upload_offset bigint NOT NULL,
                content_type text NOT NULL,
                metadata text,
                owner_id text,
                expires_at timestamp with time zone NOT NULL,
                created_at timestamp with time zone NOT NULL,
                blob_id text,
                data bytea NOT NULL,
                CONSTRAINT "PK_staged_uploads" PRIMARY KEY (id)
            );
            CREATE INDEX IF NOT EXISTS "IX_staged_uploads_expires_at" ON staged_uploads (expires_at);
            """,
            cancellationToken);
    }
}

/// <summary>
/// Version 2 of the staged-upload stream (ADR-0254): the bytes of an upload in progress are content rows of
/// <c>blob_contents</c> that the session holds, so <c>staged_uploads.data</c> goes, and the rows get their foreign key to
/// the session, which deletes them with it. Runs after version 2 of <c>Elarion.Blobs</c>, which shapes the rows.
/// </summary>
/// <remarks>
/// The bytes of each upload still in progress move into one row at offset 0; an upload is short-lived, so this copies
/// little, and the upload resumes where it was. A completed session held no bytes.
/// </remarks>
internal sealed class StagedUploadContentRowsMigration : ICodeMigration {
    /// <inheritdoc />
    public string Version => "2";

    /// <inheritdoc />
    public string Description => "Hold staged bytes in content rows";

    /// <inheritdoc />
    public Task ExecuteAsync(MigrationStepContext context, CancellationToken cancellationToken) {
        ArgumentNullException.ThrowIfNull(context);
        StoreDatabase.ThrowUnlessPostgreSql(context.Connection, StagedUploadMigrations.StoreName, BlobMigrations.Reason);
        return context.ExecuteSqlAsync(
            """
            INSERT INTO blob_contents (upload_id, byte_offset, content)
                SELECT id, 0, data FROM staged_uploads WHERE blob_id IS NULL AND length(data) > 0;
            ALTER TABLE staged_uploads DROP COLUMN data;
            ALTER TABLE blob_contents ADD CONSTRAINT "FK_blob_contents_staged_uploads_upload_id"
                FOREIGN KEY (upload_id) REFERENCES staged_uploads (id) ON DELETE CASCADE;
            """,
            cancellationToken);
    }
}

/// <summary>
/// Version 3 of the staged-upload stream (ADR-0258): an upload may get its container and name when it completes, so both
/// may be missing until then, and a completed session records the SHA-256 of its content (<c>content_sha256</c>), which a
/// repeated completion is checked against. Changes no row.
/// </summary>
internal sealed class StagedUploadPlaceMigration : ICodeMigration {
    /// <inheritdoc />
    public string Version => "3";

    /// <inheritdoc />
    public string Description => "Let a staged upload get its place at completion";

    /// <inheritdoc />
    public Task ExecuteAsync(MigrationStepContext context, CancellationToken cancellationToken) {
        ArgumentNullException.ThrowIfNull(context);
        StoreDatabase.ThrowUnlessPostgreSql(context.Connection, StagedUploadMigrations.StoreName, BlobMigrations.Reason);
        return context.ExecuteSqlAsync(
            """
            ALTER TABLE staged_uploads
                ALTER COLUMN container DROP NOT NULL,
                ALTER COLUMN name DROP NOT NULL,
                ADD COLUMN content_sha256 character varying(64);
            """,
            cancellationToken);
    }
}
