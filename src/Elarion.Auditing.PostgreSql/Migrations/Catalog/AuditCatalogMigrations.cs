using Elarion.Migrations;

namespace Elarion.Auditing.PostgreSql.Migrations.Catalog;

/// <summary>
/// The migration stream of the audit trail in the application's own store (spec 0164, FR-002): where the host keeps a store
/// per tenant, the records of calls in no tenant are kept in the tenant catalog, with a history of their own,
/// <c>elarion_catalog_audit_schema_history</c>.
/// </summary>
internal static class AuditCatalogMigrations {
    /// <summary>The stream, registered on a host that keeps a store per tenant.</summary>
    public static readonly MigrationStream Stream = new() {
        Name = "Elarion.Auditing.Catalog",
        HistoryTableName = "elarion_catalog_audit_schema_history",
        Scopes = [new MigrationStreamScope(typeof(AuditCatalogMigrations).Assembly, typeof(AuditCatalogMigrations).Namespace)],
        Store = MigrationStore.Catalog
    };
}

/// <summary>Version 1 of the stream: the table of a trail as versions 1 to 3 of <c>Elarion.Auditing</c> leave it.</summary>
internal sealed class AuditCatalogLogTableMigration : ICodeMigration {
    /// <inheritdoc />
    public string Version => "1";

    /// <inheritdoc />
    public string Description => "Create the audit log table of the application's own store";

    /// <inheritdoc />
    public Task ExecuteAsync(MigrationStepContext context, CancellationToken cancellationToken) {
        ArgumentNullException.ThrowIfNull(context);
        AuditMigrations.ThrowUnlessPostgreSql(context);
        return context.ExecuteSqlAsync(
            AuditMigrations.Table("elarion_catalog_audit_log") +
            """

            ALTER TABLE elarion_catalog_audit_log ADD COLUMN IF NOT EXISTS tenant_id text;
            CREATE INDEX IF NOT EXISTS ix_elarion_catalog_audit_log_tenant
                ON elarion_catalog_audit_log (tenant_id, occurred_at_utc) WHERE tenant_id IS NOT NULL;
            CREATE INDEX IF NOT EXISTS ix_elarion_catalog_audit_log_trace
                ON elarion_catalog_audit_log (correlation_id) WHERE correlation_id IS NOT NULL;
            """,
            cancellationToken);
    }
}
