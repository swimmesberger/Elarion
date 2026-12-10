using Elarion.Migrations;
using Elarion.Sql.Stores;

namespace Elarion.WebDav.PostgreSql.Migrations;

/// <summary>
/// The published-collection store's migration stream (ADR-0143, ADR-0145): the steps that create and change the DAV
/// tables, with a version sequence and a history of their own, <c>elarion_webdav_schema_history</c>, where the
/// connection points. The tables sit beside it, in the application's schema.
/// </summary>
internal static class WebDavMigrations {
    /// <summary>The stream, registered once by <c>AddElarionPostgreSqlWebDav</c>.</summary>
    public static readonly MigrationStream Stream = new() {
        Name = "Elarion.WebDav",
        HistoryTableName = "elarion_webdav_schema_history",
        Scopes = [new MigrationStreamScope(typeof(WebDavMigrations).Assembly, typeof(WebDavMigrations).Namespace)]
    };
}

/// <summary>
/// Version 1 of the WebDAV stream: creates <c>elarion_dav_collections</c>, <c>elarion_dav_objects</c> and
/// <c>elarion_dav_changes</c> with their keys, foreign keys and indexes, each only when it is missing. A database whose
/// EF Core model held the tables (<c>UseElarionDavStore</c>, <c>[GenerateElarionDavStore]</c> before ADR-0145) keeps
/// them and every row in them: the columns, constraints and index names are the ones that mapping produced with its
/// defaults.
/// </summary>
internal sealed class DavStoreTablesMigration : ICodeMigration {
    /// <inheritdoc />
    public string Version => "1";

    /// <inheritdoc />
    public string Description => "Create the WebDAV collection store tables";

    /// <inheritdoc />
    public Task ExecuteAsync(MigrationStepContext context, CancellationToken cancellationToken) {
        ArgumentNullException.ThrowIfNull(context);
        StoreDatabase.ThrowUnlessPostgreSql(context.Connection, "The Elarion WebDAV collection store");
        return context.ExecuteSqlAsync(
            """
            CREATE TABLE IF NOT EXISTS elarion_dav_collections (
                id uuid NOT NULL,
                kind character varying(255) NOT NULL,
                source character varying(255) NOT NULL,
                key character varying(255) NOT NULL,
                sync_seq bigint NOT NULL,
                low_water bigint NOT NULL,
                CONSTRAINT "PK_elarion_dav_collections" PRIMARY KEY (id)
            );
            CREATE TABLE IF NOT EXISTS elarion_dav_changes (
                collection_id uuid NOT NULL,
                seq bigint NOT NULL,
                name character varying(255) NOT NULL,
                op smallint NOT NULL,
                changed_at timestamp with time zone NOT NULL,
                CONSTRAINT "PK_elarion_dav_changes" PRIMARY KEY (collection_id, seq),
                CONSTRAINT "FK_elarion_dav_changes_elarion_dav_collections_collection_id" FOREIGN KEY (collection_id)
                    REFERENCES elarion_dav_collections (id) ON DELETE CASCADE
            );
            CREATE TABLE IF NOT EXISTS elarion_dav_objects (
                collection_id uuid NOT NULL,
                name character varying(255) NOT NULL,
                uid character varying(1024) NOT NULL,
                etag character varying(64) NOT NULL,
                content bytea NOT NULL,
                content_type character varying(255) NOT NULL,
                range_start timestamp with time zone,
                range_end timestamp with time zone,
                size bigint NOT NULL,
                CONSTRAINT "PK_elarion_dav_objects" PRIMARY KEY (collection_id, name),
                CONSTRAINT "FK_elarion_dav_objects_elarion_dav_collections_collection_id" FOREIGN KEY (collection_id)
                    REFERENCES elarion_dav_collections (id) ON DELETE CASCADE
            );
            CREATE UNIQUE INDEX IF NOT EXISTS "IX_elarion_dav_collections_kind_source_key"
                ON elarion_dav_collections (kind, source, key);
            CREATE INDEX IF NOT EXISTS "IX_elarion_dav_objects_collection_id_range_start_range_end"
                ON elarion_dav_objects (collection_id, range_start, range_end);
            CREATE UNIQUE INDEX IF NOT EXISTS "IX_elarion_dav_objects_collection_id_uid"
                ON elarion_dav_objects (collection_id, uid);
            """,
            cancellationToken);
    }
}
