using Elarion.Auditing.PostgreSql.Migrations;
using Elarion.Auditing.PostgreSql.Migrations.Catalog;
using Elarion.Migrations;

namespace Elarion.Auditing.PostgreSql.Sealing.Catalog;

/// <summary>
/// The migration stream of the sealing in the application's own store (spec 0164, FR-002), registered by a host that keeps
/// a store per tenant and seals its audit trail. The trail there has a chain of its own, as every tenant's has.
/// </summary>
internal static class AuditSealCatalogMigrations {
    /// <summary>The stream, registered beside <see cref="AuditCatalogMigrations.Stream"/>.</summary>
    public static readonly MigrationStream Stream = new() {
        Name = "Elarion.Auditing.Sealing.Catalog",
        HistoryTableName = "elarion_catalog_audit_seal_schema_history",
        DependsOn = [AuditCatalogMigrations.Stream.Name],
        Scopes = [new MigrationStreamScope(typeof(AuditSealCatalogMigrations).Assembly, typeof(AuditSealCatalogMigrations).Namespace)],
        Store = MigrationStore.Catalog
    };
}

/// <summary>Version 1 of the stream: the number of its seal on each record, and the chain.</summary>
internal sealed class AuditSealCatalogTableMigration : ICodeMigration {
    /// <inheritdoc />
    public string Version => "1";

    /// <inheritdoc />
    public string Description => "Create the audit seal chain of the application's own store";

    /// <inheritdoc />
    public Task ExecuteAsync(MigrationStepContext context, CancellationToken cancellationToken) {
        ArgumentNullException.ThrowIfNull(context);
        AuditMigrations.ThrowUnlessPostgreSql(context);
        return context.ExecuteSqlAsync(
            AuditSealMigrations.Tables("elarion_catalog_audit_log", "elarion_catalog_audit_seals"), cancellationToken);
    }
}
