using Elarion.Migrations;
using Elarion.Sql.Stores;
using Elarion.TenantColumns;

namespace Elarion.Auditing.PostgreSql.Migrations;

/// <summary>
/// The audit trail's migration stream (ADR-0143, ADR-0145): the steps that create and change the audit-log table,
/// with a version sequence and a history of their own, <c>elarion_audit_schema_history</c>, where the connection
/// points. The table sits beside it, in the application's schema.
/// </summary>
internal static class AuditMigrations {
    /// <summary>The stream, registered once by <c>AddElarionPostgreSqlAuditing</c>.</summary>
    public static readonly MigrationStream Stream = new() {
        Name = "Elarion.Auditing",
        HistoryTableName = "elarion_audit_schema_history",
        Scopes = [new MigrationStreamScope(typeof(AuditMigrations).Assembly, typeof(AuditMigrations).Namespace)]
    };

    /// <summary>
    /// The table of a trail as version 1 made it, with its search indexes, under the name <paramref name="log"/>. Its text
    /// does not change: what comes later is a version of its own.
    /// </summary>
    public static string Table(string log) {
        return $"""
                CREATE TABLE IF NOT EXISTS {log} (
                    id uuid NOT NULL,
                    occurred_at_utc timestamp with time zone NOT NULL,
                    action character varying(256) NOT NULL,
                    module character varying(128),
                    user_id character varying(128),
                    resource_type character varying(128),
                    resource_id character varying(256),
                    parent_resource_type character varying(128),
                    parent_resource_id character varying(256),
                    outcome character varying(16) NOT NULL,
                    error_kind character varying(32),
                    correlation_id character varying(64),
                    changes text,
                    details text,
                    CONSTRAINT "PK_{log}" PRIMARY KEY (id)
                );
                CREATE INDEX IF NOT EXISTS ix_{log}_resource
                    ON {log} (resource_type, resource_id, occurred_at_utc);
                CREATE INDEX IF NOT EXISTS ix_{log}_parent
                    ON {log} (parent_resource_type, parent_resource_id, occurred_at_utc);
                CREATE INDEX IF NOT EXISTS ix_{log}_user
                    ON {log} (user_id, occurred_at_utc);
                CREATE INDEX IF NOT EXISTS ix_{log}_occurred
                    ON {log} (occurred_at_utc);
                """;
    }

    /// <summary>Refuses a database the trail is not written for, at the host's first start.</summary>
    public static void ThrowUnlessPostgreSql(MigrationStepContext context) {
        StoreDatabase.ThrowUnlessPostgreSql(context.Connection, "The Elarion audit trail",
            "its table and statements are written for PostgreSQL");
    }
}

/// <summary>
/// Version 1 of the audit stream: creates <c>elarion_audit_log</c> and its four search indexes, each only when it is
/// missing. A database whose EF Core model held the table (<c>UseElarionAuditing</c>, <c>[GenerateElarionAuditing]</c>
/// before ADR-0145) keeps it and every record in it: the columns, the key and the index names are the ones that
/// mapping produced with its defaults.
/// </summary>
internal sealed class AuditLogTableMigration : ICodeMigration {
    /// <inheritdoc />
    public string Version => "1";

    /// <inheritdoc />
    public string Description => "Create the audit log table";

    /// <inheritdoc />
    public Task ExecuteAsync(MigrationStepContext context, CancellationToken cancellationToken) {
        ArgumentNullException.ThrowIfNull(context);
        AuditMigrations.ThrowUnlessPostgreSql(context);
        return context.ExecuteSqlAsync(AuditMigrations.Table("elarion_audit_log"), cancellationToken);
    }
}

/// <summary>
/// Version 2 of the audit stream (ADR-0318): the tenant a record was made in. Records from before keep none, since nothing
/// says which it was.
/// </summary>
internal sealed class AuditLogTenantMigration : ICodeMigration {
    /// <inheritdoc />
    public string Version => "2";

    /// <inheritdoc />
    public string Description => "Add the tenant to the audit log";

    /// <inheritdoc />
    public Task ExecuteAsync(MigrationStepContext context, CancellationToken cancellationToken) {
        ArgumentNullException.ThrowIfNull(context);
        return context.ExecuteSqlAsync(
            "ALTER TABLE elarion_audit_log ADD COLUMN IF NOT EXISTS tenant_id text;", cancellationToken);
    }
}

/// <summary>
/// Version 3 of the audit stream (ADR-0318): the indexes a tenant's newest records and the records of a trace are found by.
/// Built outside a transaction and without holding up a write, because a trail can hold years of records and every audited
/// command writes to it.
/// </summary>
internal sealed class AuditLogTenantIndexMigration : ICodeMigration {
    /// <inheritdoc />
    public string Version => "3";

    /// <inheritdoc />
    public string Description => "Index the audit log by tenant and by trace";

    /// <inheritdoc />
    public bool UseTransaction => false;

    /// <inheritdoc />
    public Task ExecuteAsync(MigrationStepContext context, CancellationToken cancellationToken) {
        ArgumentNullException.ThrowIfNull(context);
        // A build that was cut off leaves an index that is not valid and that IF NOT EXISTS would keep, so the step drops what
        // an earlier run left.
        return context.ExecuteSqlAsync(
            """
            DROP INDEX CONCURRENTLY IF EXISTS ix_elarion_audit_log_tenant;
            CREATE INDEX CONCURRENTLY ix_elarion_audit_log_tenant
                ON elarion_audit_log (tenant_id, occurred_at_utc) WHERE tenant_id IS NOT NULL;
            DROP INDEX CONCURRENTLY IF EXISTS ix_elarion_audit_log_trace;
            CREATE INDEX CONCURRENTLY ix_elarion_audit_log_trace
                ON elarion_audit_log (correlation_id) WHERE correlation_id IS NOT NULL;
            """,
            cancellationToken);
    }
}

/// <summary>
/// Version 4 of the audit stream (ADR-0327): the tenant goes, with its index. A tenant has a store of its own, so the store says
/// whose record it is.
/// </summary>
internal sealed class AuditLogWithoutTenantMigration : ICodeMigration {
    /// <inheritdoc />
    public string Version => "4";

    /// <inheritdoc />
    public string Description => "Drop the tenant from the audit log";

    /// <inheritdoc />
    public async Task ExecuteAsync(MigrationStepContext context, CancellationToken cancellationToken) {
        ArgumentNullException.ThrowIfNull(context);
        await TenantColumn.ThrowIfSharedAsync(context, "elarion_audit_log", cancellationToken).ConfigureAwait(false);
        await context.ExecuteSqlAsync("ALTER TABLE elarion_audit_log DROP COLUMN tenant_id;", cancellationToken).ConfigureAwait(false);
    }
}
