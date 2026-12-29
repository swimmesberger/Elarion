using Elarion.Migrations;
using Elarion.Sql.Stores;

namespace Elarion.Coordination.PostgreSql.Migrations;

/// <summary>
/// The role leases' migration stream (ADR-0143, ADR-0145): the steps that create and change the role-lease table, with
/// a version sequence and a history of their own, <c>elarion_coordination_schema_history</c>, where the connection
/// points. The table sits beside it, in the application's schema.
/// </summary>
internal static class RoleLeaseMigrations {
    /// <summary>The stream, registered once by <c>AddElarionPostgreSqlRoleLease</c>.</summary>
    public static readonly MigrationStream Stream = new() {
        Name = "Elarion.Coordination",
        HistoryTableName = "elarion_coordination_schema_history",
        // Not a tenant's: on a store per tenant it is in the catalog (ADR-0160).
        Store = MigrationStore.Catalog,
        Scopes = [new MigrationStreamScope(typeof(RoleLeaseMigrations).Assembly, typeof(RoleLeaseMigrations).Namespace)]
    };
}

/// <summary>
/// Version 1 of the coordination stream: creates <c>elarion_role_leases</c> only when it is missing. A database whose
/// EF Core model held the table (<c>UseElarionRoleLeases</c>, <c>[GenerateElarionRoleLeases]</c> before ADR-0145)
/// keeps it and every lease in it: the columns are the ones that mapping produced with its defaults.
/// </summary>
internal sealed class RoleLeasesTableMigration : ICodeMigration {
    /// <inheritdoc />
    public string Version => "1";

    /// <inheritdoc />
    public string Description => "Create the role leases table";

    /// <inheritdoc />
    public Task ExecuteAsync(MigrationStepContext context, CancellationToken cancellationToken) {
        ArgumentNullException.ThrowIfNull(context);
        StoreDatabase.ThrowUnlessPostgreSql(context.Connection, "The Elarion role lease store");
        return context.ExecuteSqlAsync(
            """
            CREATE TABLE IF NOT EXISTS elarion_role_leases (
                role character varying(128) NOT NULL,
                owner character varying(256) NOT NULL,
                address character varying(512),
                expires_on_utc timestamp with time zone NOT NULL,
                CONSTRAINT pk_elarion_role_leases PRIMARY KEY (role)
            );
            """,
            cancellationToken);
    }
}

/// <summary>
/// Version 2 of the coordination stream: drops the address of the holder, which only the proxy to it read (ADR-0310). The rows
/// stay, so a role keeps its holder. A node of an older version cannot renew after it and gives its roles up.
/// </summary>
internal sealed class DropHolderAddressMigration : ICodeMigration {
    /// <inheritdoc />
    public string Version => "2";

    /// <inheritdoc />
    public string Description => "Drop the address of the role's holder";

    /// <inheritdoc />
    public Task ExecuteAsync(MigrationStepContext context, CancellationToken cancellationToken) {
        ArgumentNullException.ThrowIfNull(context);
        StoreDatabase.ThrowUnlessPostgreSql(context.Connection, "The Elarion role lease store");
        return context.ExecuteSqlAsync(
            "ALTER TABLE elarion_role_leases DROP COLUMN IF EXISTS address;", cancellationToken);
    }
}
