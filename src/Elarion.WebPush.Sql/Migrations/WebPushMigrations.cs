using Elarion.Migrations;
using Elarion.Sql.Stores;

namespace Elarion.WebPush.Sql.Migrations;

/// <summary>
/// The push subscriptions' migration stream (ADR-0143, ADR-0145): the steps that create and change the push-subscription
/// table, with a version sequence and a history of their own, <c>elarion_webpush_schema_history</c>,
/// where the connection points. The table sits beside it, in the application's schema. A subscription is a user's, so
/// on a store per tenant it is in the tenant's store; the application's VAPID key pair has a stream of its own in the
/// catalog (<see cref="Keys.VapidKeyMigrations"/>, ADR-0160).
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
/// Version 1 of the Web Push stream: creates <c>elarion_push_subscriptions</c> with its two indexes, only where it is
/// missing, on PostgreSQL or SQLite. A database whose EF Core model
/// held the table (<c>UseElarionWebPush</c>, <c>[GenerateElarionWebPush]</c> before ADR-0145) keeps it and its rows: the
/// column types, constraint and index names are the ones that mapping produced with its defaults on each database.
/// </summary>
internal sealed class WebPushTablesMigration : ICodeMigration {
    /// <inheritdoc />
    public string Version => "1";

    /// <inheritdoc />
    public string Description => "Create the push subscription table";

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
                """
        };
        return context.ExecuteSqlAsync(sql, cancellationToken);
    }
}
