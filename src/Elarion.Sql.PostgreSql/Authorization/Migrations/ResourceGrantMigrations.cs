using Elarion.Migrations;
using Elarion.Sql.Stores;

namespace Elarion.Authorization.PostgreSql.Migrations;

/// <summary>
/// The resource-grants store's migration stream (ADR-0143, ADR-0145): the steps that create and change the grants
/// table, with a version sequence and a history of their own, <c>elarion_resource_grants_schema_history</c>, where the
/// connection points. The table sits beside it, in the application's schema.
/// </summary>
internal static class ResourceGrantMigrations {
    /// <summary>The stream, registered once by <c>AddElarionPostgreSqlResourceGrants</c>.</summary>
    public static readonly MigrationStream Stream = new() {
        Name = "Elarion.ResourceGrants",
        HistoryTableName = "elarion_resource_grants_schema_history",
        Scopes = [
            new MigrationStreamScope(typeof(ResourceGrantMigrations).Assembly,
                typeof(ResourceGrantMigrations).Namespace)
        ]
    };
}

/// <summary>
/// Version 1 of the resource-grants stream: creates <c>elarion_resource_grants</c> and its principal index, each only
/// when it is missing. A database whose EF Core model held the table (<c>ApplyElarionResourceGrants</c>,
/// <c>[GenerateElarionResourceGrants]</c> before ADR-0145) keeps it and every share in it: the columns, the key and the
/// index names are the ones that mapping produced with its defaults.
/// </summary>
internal sealed class ResourceGrantsTableMigration : ICodeMigration {
    /// <inheritdoc />
    public string Version => "1";

    /// <inheritdoc />
    public string Description => "Create the resource grants table";

    /// <inheritdoc />
    public Task ExecuteAsync(MigrationStepContext context, CancellationToken cancellationToken) {
        ArgumentNullException.ThrowIfNull(context);
        StoreDatabase.ThrowUnlessPostgreSql(context.Connection, "The Elarion resource-grants store");
        return context.ExecuteSqlAsync(
            """
            CREATE TABLE IF NOT EXISTS elarion_resource_grants (
                resource_type character varying(128) NOT NULL,
                resource_id character varying(256) NOT NULL,
                principal_kind character varying(32) NOT NULL,
                principal_id character varying(256) NOT NULL,
                operation character varying(64) NOT NULL,
                CONSTRAINT "PK_elarion_resource_grants"
                    PRIMARY KEY (resource_type, resource_id, principal_kind, principal_id, operation)
            );
            CREATE INDEX IF NOT EXISTS ix_elarion_resource_grants_principal
                ON elarion_resource_grants (principal_kind, principal_id);
            """,
            cancellationToken);
    }
}
