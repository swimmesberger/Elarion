using Elarion.Migrations;
using Elarion.Sql.Stores;

namespace Elarion.DataProtection.PostgreSql.Migrations;

/// <summary>The migration stream of the key ring; it runs in the catalog.</summary>
internal static class KeyRingMigrations {
    /// <summary>The stream, registered once by <c>AddElarionPostgreSqlKeyRing</c>.</summary>
    public static readonly MigrationStream Stream = new() {
        Name = "Elarion.DataProtection",
        HistoryTableName = "elarion_data_protection_schema_history",
        // The key ring belongs to the application and is read before a tenant is known (ADR-0261, decision 2).
        Store = MigrationStore.Catalog,
        Scopes = [new MigrationStreamScope(typeof(KeyRingMigrations).Assembly, typeof(KeyRingMigrations).Namespace)]
    };
}

/// <summary>Version 1: creates <c>elarion_key_ring</c>.</summary>
internal sealed class KeyRingTableMigration : ICodeMigration {
    /// <inheritdoc />
    public string Version => "1";

    /// <inheritdoc />
    public string Description => "Create the key ring table";

    /// <inheritdoc />
    public Task ExecuteAsync(MigrationStepContext context, CancellationToken cancellationToken) {
        ArgumentNullException.ThrowIfNull(context);
        StoreDatabase.ThrowUnlessPostgreSql(context.Connection, "The Elarion key ring",
            "its nodes agree on the first key under a PostgreSQL advisory lock");
        // One row per entry and master key: while the master key is being changed, every entry is there twice.
        return context.ExecuteSqlAsync(
            """
            CREATE TABLE elarion_key_ring (
                name text NOT NULL,
                master_key_id text NOT NULL,
                application_name text NOT NULL,
                payload bytea NOT NULL,
                stored_at timestamp with time zone NOT NULL,
                CONSTRAINT "PK_elarion_key_ring" PRIMARY KEY (name, master_key_id)
            );
            """,
            cancellationToken);
    }
}
