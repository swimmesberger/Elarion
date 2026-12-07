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
