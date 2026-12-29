using Elarion.Migrations;
using Elarion.Sql.Stores;

namespace Elarion.WebPush.Sql.Migrations.Keys;

/// <summary>
/// The VAPID key's migration stream (ADR-0143, ADR-0145): the steps that create and change <c>elarion_vapid_keys</c>,
/// with a version sequence and a history of their own, <c>elarion_webpush_keys_schema_history</c>, where the connection
/// points. The key pair is the application's, not a tenant's, so on a store per tenant it is in the catalog (ADR-0160);
/// on a host with one database it sits beside the subscriptions.
/// </summary>
internal static class VapidKeyMigrations {
    /// <summary>The stream, registered once by <c>AddElarionSqlWebPush</c>.</summary>
    public static readonly MigrationStream Stream = new() {
        Name = "Elarion.WebPush.Keys",
        HistoryTableName = "elarion_webpush_keys_schema_history",
        // Not a tenant's: one key pair signs every tenant's pushes (ADR-0160).
        Store = MigrationStore.Catalog,
        Scopes = [new MigrationStreamScope(typeof(VapidKeyMigrations).Assembly, typeof(VapidKeyMigrations).Namespace)]
    };
}

/// <summary>
/// Version 1 of the VAPID key stream: creates <c>elarion_vapid_keys</c> only where it is missing, on PostgreSQL or
/// SQLite. A database whose EF Core model held the table (<c>UseElarionWebPush</c> before ADR-0145) keeps it and its
/// row: the column types and the constraint name are the ones that mapping produced with its defaults on each database.
/// </summary>
internal sealed class VapidKeyTableMigration : ICodeMigration {
    /// <inheritdoc />
    public string Version => "1";

    /// <inheritdoc />
    public string Description => "Create the VAPID key table";

    /// <inheritdoc />
    public Task ExecuteAsync(MigrationStepContext context, CancellationToken cancellationToken) {
        ArgumentNullException.ThrowIfNull(context);
        var sql = StoreDatabase.PostgreSqlOrSqlite(context.Connection, WebPushMigrations.StoreName) switch {
            StoreProvider.PostgreSql =>
                """
                CREATE TABLE IF NOT EXISTS elarion_vapid_keys (
                    name character varying(64) NOT NULL,
                    public_key character varying(128) NOT NULL,
                    private_key character varying(1024) NOT NULL,
                    protection character varying(64),
                    created_on_utc timestamp with time zone NOT NULL,
                    CONSTRAINT "PK_elarion_vapid_keys" PRIMARY KEY (name)
                );
                """,
            _ =>
                """
                CREATE TABLE IF NOT EXISTS "elarion_vapid_keys" (
                    "name" TEXT NOT NULL CONSTRAINT "PK_elarion_vapid_keys" PRIMARY KEY,
                    "public_key" TEXT NOT NULL,
                    "private_key" TEXT NOT NULL,
                    "protection" TEXT NULL,
                    "created_on_utc" TEXT NOT NULL
                );
                """
        };
        return context.ExecuteSqlAsync(sql, cancellationToken);
    }
}
