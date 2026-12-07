using Elarion.Migrations;
using Elarion.Sql.Stores;

namespace Elarion.WebPush.Sql.Migrations;

/// <summary>
/// The Web Push stores' migration stream (ADR-0143, ADR-0145): the steps that create and change the push-subscription
/// and VAPID-key tables, with a version sequence and a history of their own, <c>elarion_webpush_schema_history</c>,
/// where the connection points. The tables sit beside it, in the application's schema.
/// </summary>
internal static class WebPushMigrations {
    /// <summary>The stores, as messages name them.</summary>
    public const string StoreName = "The Elarion Web Push stores";

    /// <summary>The stream, registered once by <c>AddElarionSqlWebPush</c>.</summary>
    public static readonly MigrationStream Stream = new() {
        Name = "Elarion.WebPush",
        HistoryTableName = "elarion_webpush_schema_history",
        Scopes = [new MigrationStreamScope(typeof(WebPushMigrations).Assembly, typeof(WebPushMigrations).Namespace)]
    };
}

/// <summary>
/// Version 1 of the Web Push stream: creates <c>elarion_push_subscriptions</c> with its two indexes and
/// <c>elarion_vapid_keys</c>, each only where it is missing, on PostgreSQL or SQLite. A database whose EF Core model
/// held the tables (<c>UseElarionWebPush</c>, <c>[GenerateElarionWebPush]</c> before ADR-0145) keeps them and their rows:
/// the column types, constraint and index names are the ones that mapping produced with its defaults on each database.
/// </summary>
internal sealed class WebPushTablesMigration : ICodeMigration {
    /// <inheritdoc />
    public string Version => "1";

    /// <inheritdoc />
    public string Description => "Create the push subscription and VAPID key tables";

    /// <inheritdoc />
    public Task ExecuteAsync(MigrationStepContext context, CancellationToken cancellationToken) {
        ArgumentNullException.ThrowIfNull(context);
        var sql = StoreDatabase.PostgreSqlOrSqlite(context.Connection, WebPushMigrations.StoreName) switch {
            StoreProvider.PostgreSql =>
                """
                CREATE TABLE IF NOT EXISTS elarion_push_subscriptions (
                    id uuid NOT NULL,
                    endpoint character varying(2048) NOT NULL,
                    p256dh character varying(128) NOT NULL,
                    auth character varying(64) NOT NULL,
                    user_id character varying(256) NOT NULL,
                    user_agent character varying(512),
                    created_on_utc timestamp with time zone NOT NULL,
                    last_seen_on_utc timestamp with time zone NOT NULL,
                    CONSTRAINT "PK_elarion_push_subscriptions" PRIMARY KEY (id)
                );
                CREATE UNIQUE INDEX IF NOT EXISTS "IX_elarion_push_subscriptions_endpoint"
                    ON elarion_push_subscriptions (endpoint);
                CREATE INDEX IF NOT EXISTS "IX_elarion_push_subscriptions_user_id"
                    ON elarion_push_subscriptions (user_id);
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
                CREATE TABLE IF NOT EXISTS "elarion_push_subscriptions" (
                    "id" TEXT NOT NULL CONSTRAINT "PK_elarion_push_subscriptions" PRIMARY KEY,
                    "endpoint" TEXT NOT NULL,
                    "p256dh" TEXT NOT NULL,
                    "auth" TEXT NOT NULL,
                    "user_id" TEXT NOT NULL,
                    "user_agent" TEXT NULL,
                    "created_on_utc" TEXT NOT NULL,
                    "last_seen_on_utc" TEXT NOT NULL
                );
                CREATE UNIQUE INDEX IF NOT EXISTS "IX_elarion_push_subscriptions_endpoint"
                    ON "elarion_push_subscriptions" ("endpoint");
                CREATE INDEX IF NOT EXISTS "IX_elarion_push_subscriptions_user_id"
                    ON "elarion_push_subscriptions" ("user_id");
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
