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
        Store = MigrationStore.Own,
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


/// <summary>
/// Version 3 of the app-password stream (spec 0094): the service accounts, and on an app password its service account and
/// the rotation that replaced it. A stored app password stays valid as a person's: it has a user id, and nothing replaced
/// it.
/// </summary>
/// <remarks>
/// <c>replaced_by_id</c> has no foreign key: a revoked or expired successor may be gone while the one it replaced is
/// deleted in the same statement, and nothing reads the successor through it.
/// </remarks>
internal sealed class ServiceAccountsMigration : ICodeMigration {
    /// <inheritdoc />
    public string Version => "3";

    /// <inheritdoc />
    public string Description => "Create the service accounts table and add the app password rotation";

    /// <inheritdoc />
    public Task ExecuteAsync(MigrationStepContext context, CancellationToken cancellationToken) {
        ArgumentNullException.ThrowIfNull(context);
        StoreDatabase.ThrowUnlessPostgreSql(context.Connection, "The Elarion app-password store");
        return context.ExecuteSqlAsync(
            """
            CREATE TABLE IF NOT EXISTS elarion_service_accounts (
                id uuid NOT NULL,
                name character varying(200) NOT NULL,
                description character varying(1000),
                roles text[] NOT NULL,
                created_at timestamp with time zone NOT NULL,
                disabled_at timestamp with time zone,
                CONSTRAINT "PK_elarion_service_accounts" PRIMARY KEY (id)
            );
            CREATE UNIQUE INDEX IF NOT EXISTS "IX_elarion_service_accounts_name" ON elarion_service_accounts (lower(name));

            ALTER TABLE elarion_app_passwords ALTER COLUMN user_id DROP NOT NULL;
            ALTER TABLE elarion_app_passwords ADD COLUMN IF NOT EXISTS service_account_id uuid
                CONSTRAINT "FK_elarion_app_passwords_service_account_id"
                REFERENCES elarion_service_accounts (id) ON DELETE CASCADE;
            ALTER TABLE elarion_app_passwords ADD COLUMN IF NOT EXISTS replaced_at timestamp with time zone;
            ALTER TABLE elarion_app_passwords ADD COLUMN IF NOT EXISTS replaced_by_id uuid;
            ALTER TABLE elarion_app_passwords DROP CONSTRAINT IF EXISTS "CK_elarion_app_passwords_owner";
            ALTER TABLE elarion_app_passwords ADD CONSTRAINT "CK_elarion_app_passwords_owner"
                CHECK (num_nonnulls(user_id, service_account_id) = 1);
            CREATE INDEX IF NOT EXISTS "IX_elarion_app_passwords_service_account_id"
                ON elarion_app_passwords (service_account_id) WHERE service_account_id IS NOT NULL;
            CREATE INDEX IF NOT EXISTS "IX_elarion_app_passwords_replaced_by_id"
                ON elarion_app_passwords (replaced_by_id) WHERE replaced_by_id IS NOT NULL;
            """,
            cancellationToken);
    }
}

/// <summary>
/// Version 4 of the app-password stream (spec 0107): what uses an app password for its owner, a kind and an id. A stored
/// app password stays valid without one.
/// </summary>
internal sealed class AppPasswordHolderMigration : ICodeMigration {
    /// <inheritdoc />
    public string Version => "4";

    /// <inheritdoc />
    public string Description => "Add the app password holder";

    /// <inheritdoc />
    public Task ExecuteAsync(MigrationStepContext context, CancellationToken cancellationToken) {
        ArgumentNullException.ThrowIfNull(context);
        StoreDatabase.ThrowUnlessPostgreSql(context.Connection, "The Elarion app-password store");
        return context.ExecuteSqlAsync(
            """
            ALTER TABLE elarion_app_passwords ADD COLUMN IF NOT EXISTS holder_kind character varying(64);
            ALTER TABLE elarion_app_passwords ADD COLUMN IF NOT EXISTS holder_id character varying(256);
            ALTER TABLE elarion_app_passwords DROP CONSTRAINT IF EXISTS "CK_elarion_app_passwords_holder";
            ALTER TABLE elarion_app_passwords ADD CONSTRAINT "CK_elarion_app_passwords_holder"
                CHECK (num_nonnulls(holder_kind, holder_id) <> 1);
            CREATE INDEX IF NOT EXISTS "IX_elarion_app_passwords_holder"
                ON elarion_app_passwords (holder_kind, holder_id) WHERE holder_kind IS NOT NULL;
            """,
            cancellationToken);
    }
}

/// <summary>
/// Version 5 of the app-password stream (spec 0167): what a service account may do beside its roles, and whether it signs in
/// with app passwords. The defaults keep every stored account as it is: no permission of its own, app passwords allowed.
/// </summary>
internal sealed class ServiceAccountPermissionsMigration : ICodeMigration {
    /// <inheritdoc />
    public string Version => "5";

    /// <inheritdoc />
    public string Description => "Add the permissions of a service account and its refusal of app passwords";

    /// <inheritdoc />
    public Task ExecuteAsync(MigrationStepContext context, CancellationToken cancellationToken) {
        ArgumentNullException.ThrowIfNull(context);
        StoreDatabase.ThrowUnlessPostgreSql(context.Connection, "The Elarion app-password store");
        return context.ExecuteSqlAsync(
            """
            ALTER TABLE elarion_service_accounts ADD COLUMN IF NOT EXISTS permissions text[] NOT NULL DEFAULT '{}';
            ALTER TABLE elarion_service_accounts ADD COLUMN IF NOT EXISTS allows_app_passwords boolean NOT NULL DEFAULT true;
            """,
            cancellationToken);
    }
}

/// <summary>
/// Version 6 of the app-password stream (spec 0168): the version of a service account, by which an update notices that somebody
/// changed the account since it was read.
/// </summary>
internal sealed class ServiceAccountVersionMigration : ICodeMigration {
    /// <inheritdoc />
    public string Version => "6";

    /// <inheritdoc />
    public string Description => "Add the version of a service account";

    /// <inheritdoc />
    public Task ExecuteAsync(MigrationStepContext context, CancellationToken cancellationToken) {
        ArgumentNullException.ThrowIfNull(context);
        StoreDatabase.ThrowUnlessPostgreSql(context.Connection, "The Elarion app-password store");
        return context.ExecuteSqlAsync(
            "ALTER TABLE elarion_service_accounts ADD COLUMN IF NOT EXISTS version bigint NOT NULL DEFAULT 1;", cancellationToken);
    }
}
