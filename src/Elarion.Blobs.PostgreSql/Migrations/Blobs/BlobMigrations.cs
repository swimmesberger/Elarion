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
