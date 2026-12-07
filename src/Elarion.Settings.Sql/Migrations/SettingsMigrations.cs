using Elarion.Migrations;
using Elarion.Sql.Stores;

namespace Elarion.Settings.Sql.Migrations;

/// <summary>
/// The settings store's migration stream (ADR-0143, ADR-0145): the steps that create and change the settings table,
/// with a version sequence and a history of their own, <c>elarion_settings_schema_history</c>, where the connection
/// points. The table sits beside it, in the application's schema.
/// </summary>
internal static class SettingsMigrations {
    /// <summary>The store, as messages name it.</summary>
    public const string StoreName = "The Elarion settings store";

    /// <summary>The stream, registered once by <c>AddElarionSqlSettings</c>.</summary>
    public static readonly MigrationStream Stream = new() {
        Name = "Elarion.Settings",
        HistoryTableName = "elarion_settings_schema_history",
        Scopes = [new MigrationStreamScope(typeof(SettingsMigrations).Assembly, typeof(SettingsMigrations).Namespace)]
    };
}

/// <summary>
/// Version 1 of the settings stream: creates <c>elarion_settings</c> only when it is missing, on PostgreSQL or SQLite.
/// A database whose EF Core model held the table (<c>UseElarionSettings</c>, <c>[GenerateElarionSettings]</c> before
/// ADR-0145) keeps it and every setting in it: the column types and constraint names are the ones that mapping
/// produced with its defaults on each database.
/// </summary>
internal sealed class SettingsTableMigration : ICodeMigration {
    /// <inheritdoc />
    public string Version => "1";

    /// <inheritdoc />
    public string Description => "Create the settings table";

    /// <inheritdoc />
    public Task ExecuteAsync(MigrationStepContext context, CancellationToken cancellationToken) {
        ArgumentNullException.ThrowIfNull(context);
        var sql = StoreDatabase.PostgreSqlOrSqlite(context.Connection, SettingsMigrations.StoreName) switch {
            StoreProvider.PostgreSql =>
                """
                CREATE TABLE IF NOT EXISTS elarion_settings (
                    kind character varying(64) NOT NULL,
                    owner character varying(256) NOT NULL,
                    key character varying(512) NOT NULL,
                    value text,
                    protection character varying(64),
                    updated_on_utc timestamp with time zone NOT NULL,
                    version integer NOT NULL,
                    CONSTRAINT "PK_elarion_settings" PRIMARY KEY (kind, owner, key)
                );
                """,
            _ =>
                """
                CREATE TABLE IF NOT EXISTS "elarion_settings" (
                    "kind" TEXT NOT NULL,
                    "owner" TEXT NOT NULL,
                    "key" TEXT NOT NULL,
                    "value" TEXT NULL,
                    "protection" TEXT NULL,
                    "updated_on_utc" TEXT NOT NULL,
                    "version" INTEGER NOT NULL,
                    CONSTRAINT "PK_elarion_settings" PRIMARY KEY ("kind", "owner", "key")
                );
                """
        };
        return context.ExecuteSqlAsync(sql, cancellationToken);
    }
}
