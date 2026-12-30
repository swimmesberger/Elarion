using Elarion.Migrations;
using Elarion.Sql.Stores;
using Elarion.TenantColumns;

namespace Elarion.ClientCommands.PostgreSql.Migrations;

/// <summary>
/// The migration stream of client commands (spec 0144): they commit with the application's data, so in a host with several
/// stores each has its own.
/// </summary>
internal static class ClientCommandMigrations {
    /// <summary>The stream, registered once by whichever package keeps commands.</summary>
    public static readonly MigrationStream Stream = new() {
        Name = "Elarion.ClientCommands",
        HistoryTableName = "elarion_client_commands_schema_history",
        Scopes = [new MigrationStreamScope(typeof(ClientCommandMigrations).Assembly, typeof(ClientCommandMigrations).Namespace)]
    };
}

/// <summary>Version 1: creates <c>elarion_client_commands</c>.</summary>
internal sealed class ClientCommandTableMigration : ICodeMigration {
    /// <inheritdoc />
    public string Version => "1";

    /// <inheritdoc />
    public string Description => "Create the table of client commands";

    /// <inheritdoc />
    public Task ExecuteAsync(MigrationStepContext context, CancellationToken cancellationToken) {
        ArgumentNullException.ThrowIfNull(context);
        StoreDatabase.ThrowUnlessPostgreSql(context.Connection, "The Elarion client command store",
            "it comes with Elarion.ClientCommands and Elarion.Devices, and its claims rely on PostgreSQL's row and advisory locks");
        // The states below 3 are the open ones. Which command is next and which is overdue is the queue's to say (ADR-0291).
        return context.ExecuteSqlAsync(
            """
            CREATE TABLE elarion_client_commands (
                id uuid NOT NULL,
                seq bigint GENERATED ALWAYS AS IDENTITY NOT NULL,
                queue character varying(64) NOT NULL,
                principal_id text NOT NULL,
                tenant_id text,
                label character varying(64),
                name character varying(64) NOT NULL,
                arguments json NOT NULL,
                state smallint NOT NULL,
                runs_for interval NOT NULL,
                created_at timestamp with time zone NOT NULL,
                expires_at timestamp with time zone NOT NULL,
                sent_at timestamp with time zone,
                ended_at timestamp with time zone,
                result json,
                error character varying(500),
                CONSTRAINT "PK_elarion_client_commands" PRIMARY KEY (id)
            );
            CREATE INDEX "IX_elarion_client_commands_principal_id_seq" ON elarion_client_commands (queue, principal_id, seq DESC);
            CREATE INDEX "IX_elarion_client_commands_open" ON elarion_client_commands (queue, principal_id, tenant_id, seq) WHERE state < 3;
            CREATE INDEX "IX_elarion_client_commands_ended_at" ON elarion_client_commands (queue, ended_at) WHERE state >= 3;
            """,
            cancellationToken);
    }
}

/// <summary>Version 2: a command is in the store of its principal, so no row names a tenant (ADR-0327).</summary>
internal sealed class ClientCommandsWithoutTenantMigration : ICodeMigration {
    /// <inheritdoc />
    public string Version => "2";

    /// <inheritdoc />
    public string Description => "Drop the tenant of a client command";

    /// <inheritdoc />
    public async Task ExecuteAsync(MigrationStepContext context, CancellationToken cancellationToken) {
        ArgumentNullException.ThrowIfNull(context);
        await TenantColumn.ThrowIfSharedAsync(context, "elarion_client_commands", cancellationToken).ConfigureAwait(false);
        await context.ExecuteSqlAsync(
            """
            DROP INDEX "IX_elarion_client_commands_open";
            ALTER TABLE elarion_client_commands DROP COLUMN tenant_id;
            CREATE INDEX "IX_elarion_client_commands_open" ON elarion_client_commands (queue, principal_id, seq) WHERE state < 3;
            """,
            cancellationToken).ConfigureAwait(false);
    }
}
