using Elarion.Migrations;
using Elarion.Sql.Stores;

namespace Elarion.Connections.PostgreSql.Migrations;

/// <summary>The migration stream of the client calls on their way between nodes; it runs in the catalog.</summary>
internal static class ClientCallMigrations {
    /// <summary>The stream, registered once by <c>AddElarionPostgreSqlClientCalls</c>.</summary>
    public static readonly MigrationStream Stream = new() {
        Name = "Elarion.Connections",
        HistoryTableName = "elarion_connections_schema_history",
        // Every node has the catalog, whichever tenants it serves (ADR-0160).
        Store = MigrationStore.Catalog,
        Scopes = [new MigrationStreamScope(typeof(ClientCallMigrations).Assembly, typeof(ClientCallMigrations).Namespace)]
    };
}

/// <summary>Version 1: creates <c>elarion_client_calls</c>.</summary>
internal sealed class ClientCallTableMigration : ICodeMigration {
    /// <inheritdoc />
    public string Version => "1";

    /// <inheritdoc />
    public string Description => "Create the table of client calls on their way between nodes";

    /// <inheritdoc />
    public Task ExecuteAsync(MigrationStepContext context, CancellationToken cancellationToken) {
        ArgumentNullException.ThrowIfNull(context);
        StoreDatabase.ThrowUnlessPostgreSql(context.Connection, "The Elarion client call relay",
            "it comes with Elarion.Connections.PostgreSql and Elarion.Devices, whose nodes wake each other with LISTEN and NOTIFY");
        // Unlogged: a call lives for a minute and is worth nothing after a crash. There are few rows, so the clean-up needs
        // no index.
        return context.ExecuteSqlAsync(
            """
            CREATE UNLOGGED TABLE elarion_client_calls (
                id uuid NOT NULL,
                connection_id text,
                principal_id text,
                name character varying(64) NOT NULL,
                arguments text NOT NULL,
                created_at timestamp with time zone NOT NULL,
                expires_at timestamp with time zone NOT NULL,
                taken_at timestamp with time zone,
                outcome smallint,
                result text,
                error text,
                CONSTRAINT "PK_elarion_client_calls" PRIMARY KEY (id)
            );
            """,
            cancellationToken);
    }
}
