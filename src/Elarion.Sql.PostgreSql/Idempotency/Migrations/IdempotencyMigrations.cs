using Elarion.Migrations;
using Elarion.Sql.Stores;

namespace Elarion.Idempotency.PostgreSql.Migrations;

/// <summary>
/// The idempotency store's migration stream (ADR-0143, ADR-0145): the steps that create and change the
/// idempotency-keys table, with a version sequence and a history of their own,
/// <c>elarion_idempotency_schema_history</c>, where the connection points. The table sits beside it, in the
/// application's schema.
/// </summary>
internal static class IdempotencyMigrations {
    /// <summary>The stream, registered once by <c>AddElarionPostgreSqlIdempotency</c>.</summary>
    public static readonly MigrationStream Stream = new() {
        Name = "Elarion.Idempotency",
        HistoryTableName = "elarion_idempotency_schema_history",
        Scopes = [new MigrationStreamScope(typeof(IdempotencyMigrations).Assembly, typeof(IdempotencyMigrations).Namespace)]
    };
}

/// <summary>
/// Version 1 of the idempotency stream: creates <c>elarion_idempotency_keys</c> and its purge index, each only when it
/// is missing. A database whose EF Core model held the table (<c>ApplyElarionIdempotencyKeys</c>,
/// <c>[GenerateElarionIdempotencyKeys]</c> before ADR-0145) keeps it and every key in it: the columns and index names
/// are the ones that mapping produced with its defaults.
/// </summary>
internal sealed class IdempotencyKeysTableMigration : ICodeMigration {
    /// <inheritdoc />
    public string Version => "1";

    /// <inheritdoc />
    public string Description => "Create the idempotency keys table";

    /// <inheritdoc />
    public Task ExecuteAsync(MigrationStepContext context, CancellationToken cancellationToken) {
        ArgumentNullException.ThrowIfNull(context);
        StoreDatabase.ThrowUnlessPostgreSql(context.Connection, "The Elarion idempotency store");
        return context.ExecuteSqlAsync(
            """
            CREATE TABLE IF NOT EXISTS elarion_idempotency_keys (
                operation character varying(256) NOT NULL,
                scope character varying(32) NOT NULL,
                owner character varying(128) NOT NULL,
                key character varying(256) NOT NULL,
                fingerprint character varying(128) NOT NULL,
                completed boolean NOT NULL,
                is_failure boolean NOT NULL,
                payload text,
                created_on_utc timestamp with time zone NOT NULL,
                completed_on_utc timestamp with time zone,
                expires_on_utc timestamp with time zone,
                version integer NOT NULL,
                CONSTRAINT pk_elarion_idempotency_keys PRIMARY KEY (operation, scope, owner, key)
            );
            CREATE INDEX IF NOT EXISTS ix_elarion_idempotency_keys_purge
                ON elarion_idempotency_keys (completed, expires_on_utc);
            """,
            cancellationToken);
    }
}
