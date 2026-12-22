using Elarion.Migrations;
using Elarion.Sql.Stores;

namespace Elarion.Blobs.PostgreSql.Migrations.Blobs;

/// <summary>
/// The blob store's migration stream (ADR-0143, ADR-0145): the steps that create and change <c>stored_blobs</c> and
/// <c>blob_contents</c>, with a version sequence and a history of their own, <c>elarion_blobs_schema_history</c>, where
/// the connection points. The tables sit beside it, in the application's schema.
/// </summary>
internal static class BlobMigrations {
    /// <summary>The store, as a migration step's refusal names it.</summary>
    public const string StoreName = "The Elarion PostgreSQL blob store";

    /// <summary>Why the store needs PostgreSQL, as a migration step's refusal says it.</summary>
    public const string Reason = "it streams content through Npgsql into bytea columns";

    /// <summary>The stream, registered once by <c>AddElarionPostgreSqlBlobStore</c>.</summary>
    public static readonly MigrationStream Stream = new() {
        Name = "Elarion.Blobs",
        HistoryTableName = "elarion_blobs_schema_history",
        Scopes = [new MigrationStreamScope(typeof(BlobMigrations).Assembly, typeof(BlobMigrations).Namespace)]
    };
}

/// <summary>
/// Version 1 of the blob stream: creates <c>stored_blobs</c>, <c>blob_contents</c> and their indexes, each only when it
/// is missing. A database whose EF Core model held the tables (<c>UseElarionBlobStorage</c>,
/// <c>[GenerateElarionBlobStorage]</c> before ADR-0145) keeps them and every blob in them: the columns, keys and index
/// names are the ones that mapping produced with its defaults.
/// </summary>
internal sealed class BlobTablesMigration : ICodeMigration {
    /// <inheritdoc />
    public string Version => "1";

    /// <inheritdoc />
    public string Description => "Create the blob tables";

    /// <inheritdoc />
    public Task ExecuteAsync(MigrationStepContext context, CancellationToken cancellationToken) {
        ArgumentNullException.ThrowIfNull(context);
        StoreDatabase.ThrowUnlessPostgreSql(context.Connection, BlobMigrations.StoreName, BlobMigrations.Reason);
        return context.ExecuteSqlAsync(
            """
            CREATE TABLE IF NOT EXISTS stored_blobs (
                id text NOT NULL,
                container text NOT NULL,
                name text NOT NULL,
                content_type text NOT NULL,
                size bigint NOT NULL,
                created_at timestamp with time zone NOT NULL,
                state integer NOT NULL,
                expires_at timestamp with time zone,
                owner_id text,
                content_sha256 character varying(64),
                CONSTRAINT "PK_stored_blobs" PRIMARY KEY (id)
            );
            CREATE TABLE IF NOT EXISTS blob_contents (
                blob_id text NOT NULL,
                data bytea NOT NULL,
                CONSTRAINT "PK_blob_contents" PRIMARY KEY (blob_id),
                CONSTRAINT "FK_blob_contents_stored_blobs_blob_id" FOREIGN KEY (blob_id)
                    REFERENCES stored_blobs (id) ON DELETE CASCADE
            );
            CREATE UNIQUE INDEX IF NOT EXISTS "IX_stored_blobs_container_name" ON stored_blobs (container, name);
            CREATE INDEX IF NOT EXISTS "IX_stored_blobs_expires_at" ON stored_blobs (expires_at)
                WHERE state = 0 AND expires_at IS NOT NULL;
            """,
            cancellationToken);
    }
}

/// <summary>
/// Version 2 of the blob stream (ADR-0254): <c>blob_contents</c> becomes content rows. A row belongs to a blob
/// (<c>blob_id</c>) or, while it is in progress, to a staged upload (<c>upload_id</c>, whose foreign key the
/// <c>Elarion.Blobs.StagedUploads</c> stream adds), starts at <c>byte_offset</c>, keeps its <c>content</c>
/// uncompressed out of line (<c>STORAGE EXTERNAL</c>), and has a key of its own, <c>id</c>.
/// </summary>
/// <remarks>
/// <para>
/// Content stored before keeps its one row: it becomes the row at offset 0 of its blob, which the store reads as any
/// other. Nothing is copied: the columns are added without a default that would rewrite the table, and the one
/// <c>UPDATE</c> that numbers the old rows leaves their bytes alone, so PostgreSQL keeps each stored value where
/// it is. Such a blob is cut into rows the next time it is saved.
/// </para>
/// <para>
/// The old key goes only after that <c>UPDATE</c>: a table that a publication publishes takes no <c>UPDATE</c> without
/// one. Its name is looked up, since a naming convention of the EF Core model that created the table may have chosen it.
/// </para>
/// <para>
/// <c>data</c> becomes <c>content</c> so that a node of the release before fails on it. It reads one row per blob, and
/// would otherwise serve the first row of a longer blob as if it were the whole.
/// </para>
/// </remarks>
internal sealed class BlobContentRowsMigration : ICodeMigration {
    /// <inheritdoc />
    public string Version => "2";

    /// <inheritdoc />
    public string Description => "Store blob content in rows of a fixed size";

    /// <inheritdoc />
    public Task ExecuteAsync(MigrationStepContext context, CancellationToken cancellationToken) {
        ArgumentNullException.ThrowIfNull(context);
        StoreDatabase.ThrowUnlessPostgreSql(context.Connection, BlobMigrations.StoreName, BlobMigrations.Reason);
        return context.ExecuteSqlAsync(
            """
            ALTER TABLE blob_contents ADD COLUMN id bigint;
            ALTER TABLE blob_contents ADD COLUMN upload_id text;
            ALTER TABLE blob_contents ADD COLUMN byte_offset bigint NOT NULL DEFAULT 0;
            ALTER TABLE blob_contents ALTER COLUMN byte_offset DROP DEFAULT;
            ALTER TABLE blob_contents RENAME COLUMN data TO content;
            ALTER TABLE blob_contents ALTER COLUMN content SET STORAGE EXTERNAL;
            CREATE SEQUENCE blob_contents_id_seq AS bigint OWNED BY blob_contents.id;
            UPDATE blob_contents SET id = nextval('blob_contents_id_seq');
            ALTER TABLE blob_contents ALTER COLUMN id SET DEFAULT nextval('blob_contents_id_seq');
            ALTER TABLE blob_contents ALTER COLUMN id SET NOT NULL;
            DO $$
            DECLARE
                old_key name := (SELECT conname FROM pg_constraint
                                 WHERE conrelid = 'blob_contents'::regclass AND contype = 'p');
            BEGIN
                EXECUTE format('ALTER TABLE blob_contents DROP CONSTRAINT %I', old_key);
            END $$;
            ALTER TABLE blob_contents ALTER COLUMN blob_id DROP NOT NULL;
            ALTER TABLE blob_contents ADD CONSTRAINT "PK_blob_contents" PRIMARY KEY (id);
            ALTER TABLE blob_contents ADD CONSTRAINT "CK_blob_contents_owner"
                CHECK (num_nonnulls(blob_id, upload_id) = 1);
            CREATE UNIQUE INDEX "IX_blob_contents_blob_id_byte_offset" ON blob_contents (blob_id, byte_offset)
                WHERE blob_id IS NOT NULL;
            CREATE UNIQUE INDEX "IX_blob_contents_upload_id_byte_offset" ON blob_contents (upload_id, byte_offset)
                WHERE upload_id IS NOT NULL;
            """,
            cancellationToken);
    }
}
