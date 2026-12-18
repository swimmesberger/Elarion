using Elarion.Migrations;
using Elarion.Sql.Stores;

namespace Elarion.AppPasswords.PostgreSql.Migrations;

/// <summary>
/// The app-password store's migration stream (ADR-0143, ADR-0145): the steps that create and change the app-password
/// table, with a version sequence and a history of their own, <c>elarion_app_passwords_schema_history</c>, where the
/// connection points. The table sits beside it, in the application's schema.
/// </summary>
internal static class AppPasswordMigrations {
    /// <summary>The stream, registered once by <c>AddElarionPostgreSqlAppPasswords</c>.</summary>
    public static readonly MigrationStream Stream = new() {
        Name = "Elarion.AppPasswords",
        HistoryTableName = "elarion_app_passwords_schema_history",
        // Not a tenant's: on a store per tenant it is in the catalog (ADR-0160).
        Store = MigrationStore.Catalog,
        Scopes = [new MigrationStreamScope(typeof(AppPasswordMigrations).Assembly, typeof(AppPasswordMigrations).Namespace)]
    };
}

/// <summary>
/// Version 1 of the app-password stream: creates <c>elarion_app_passwords</c> and its indexes, each only when it is
/// missing. A database whose EF Core model held the table (<c>UseElarionAppPasswords</c>,
/// <c>[GenerateElarionAppPasswords]</c> before ADR-0145) keeps it and every password in it: the columns, the key and
/// the index names are the ones that mapping produced with its defaults.
/// </summary>
internal sealed class AppPasswordsTableMigration : ICodeMigration {
    /// <inheritdoc />
    public string Version => "1";

    /// <inheritdoc />
    public string Description => "Create the app passwords table";

    /// <inheritdoc />
    public Task ExecuteAsync(MigrationStepContext context, CancellationToken cancellationToken) {
        ArgumentNullException.ThrowIfNull(context);
        StoreDatabase.ThrowUnlessPostgreSql(context.Connection, "The Elarion app-password store");
        return context.ExecuteSqlAsync(
            """
            CREATE TABLE IF NOT EXISTS elarion_app_passwords (
                id uuid NOT NULL,
                user_id character varying(256) NOT NULL,
                name character varying(200) NOT NULL,
                scope character varying(200) NOT NULL,
                hash character varying(64) NOT NULL,
                created_at timestamp with time zone NOT NULL,
                last_used_at timestamp with time zone,
                CONSTRAINT "PK_elarion_app_passwords" PRIMARY KEY (id)
            );
            CREATE UNIQUE INDEX IF NOT EXISTS "IX_elarion_app_passwords_hash" ON elarion_app_passwords (hash);
            CREATE INDEX IF NOT EXISTS "IX_elarion_app_passwords_user_id" ON elarion_app_passwords (user_id);
            """,
            cancellationToken);
    }
}

/// <summary>
/// Version 2 of the app-password stream (spec 0081): the expiry column, and a scope column wide enough for an API scope
/// that names many permissions. Existing passwords keep working: they get no expiry.
/// </summary>
internal sealed class AppPasswordsExpiryMigration : ICodeMigration {
    /// <inheritdoc />
    public string Version => "2";

    /// <inheritdoc />
    public string Description => "Add the app password expiry and widen the scope";

    /// <inheritdoc />
    public Task ExecuteAsync(MigrationStepContext context, CancellationToken cancellationToken) {
        ArgumentNullException.ThrowIfNull(context);
        StoreDatabase.ThrowUnlessPostgreSql(context.Connection, "The Elarion app-password store");
        return context.ExecuteSqlAsync(
            """
            ALTER TABLE elarion_app_passwords ADD COLUMN IF NOT EXISTS expires_at timestamp with time zone;
            ALTER TABLE elarion_app_passwords ALTER COLUMN scope TYPE character varying(2000);
            """,
            cancellationToken);
    }
}
