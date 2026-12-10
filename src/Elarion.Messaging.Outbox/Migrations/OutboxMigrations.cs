using Elarion.Migrations;
using Elarion.Sql.Stores;

namespace Elarion.Messaging.Outbox.Migrations;

/// <summary>
/// The outbox's migration stream (ADR-0143, ADR-0145): the steps that create and change the outbox table, with a
/// version sequence and a history of their own, <c>elarion_outbox_schema_history</c>, where the connection points.
/// The table sits beside it, in the application's schema.
/// </summary>
internal static class OutboxMigrations {
    /// <summary>The stream, registered once by <c>AddElarionOutbox</c>.</summary>
    public static readonly MigrationStream Stream = new() {
        Name = "Elarion.Outbox",
        HistoryTableName = "elarion_outbox_schema_history",
        Scopes = [new MigrationStreamScope(typeof(OutboxMigrations).Assembly, typeof(OutboxMigrations).Namespace)]
    };
}

/// <summary>
/// Version 1 of the outbox stream: creates <c>elarion_outbox_messages</c>, its claim index over the pending rows and its
/// purge index over the processed ones, each only when it is missing. A database whose EF Core model held the table
/// (<c>UseElarionOutbox</c>, <c>[GenerateElarionOutbox]</c> before ADR-0145) keeps it and every row in it: the columns
/// and index names are the ones that mapping produced with its defaults.
/// </summary>
internal sealed class OutboxTableMigration : ICodeMigration {
    /// <inheritdoc />
    public string Version => "1";

    /// <inheritdoc />
    public string Description => "Create the outbox table";

    /// <inheritdoc />
    public Task ExecuteAsync(MigrationStepContext context, CancellationToken cancellationToken) {
        ArgumentNullException.ThrowIfNull(context);
        StoreDatabase.ThrowUnlessPostgreSql(context.Connection, "The Elarion outbox");
        return context.ExecuteSqlAsync(
            """
            CREATE TABLE IF NOT EXISTS elarion_outbox_messages (
                id uuid NOT NULL,
                message_id uuid NOT NULL,
                occurred_on_utc timestamp with time zone NOT NULL,
                event_type text NOT NULL,
                payload text NOT NULL,
                correlation_id uuid NOT NULL,
                trace_parent character varying(55),
                consumer_ids text,
                target_role character varying(200),
                attempts integer NOT NULL,
                processed_on_utc timestamp with time zone,
                lock_id uuid,
                locked_until_utc timestamp with time zone,
                error text,
                CONSTRAINT pk_elarion_outbox_messages PRIMARY KEY (id)
            );
            CREATE INDEX IF NOT EXISTS ix_elarion_outbox_messages_claim
                ON elarion_outbox_messages (target_role, occurred_on_utc, id) WHERE processed_on_utc IS NULL;
            CREATE INDEX IF NOT EXISTS ix_elarion_outbox_messages_purge
                ON elarion_outbox_messages (processed_on_utc) WHERE processed_on_utc IS NOT NULL;
            """,
            cancellationToken);
    }
}

/// <summary>
/// Version 2 of the outbox stream: the tenant an event was published in, so its consumers run in that tenant's scope
/// (ADR-0190). Rows written before it name none and are delivered as before.
/// </summary>
internal sealed class OutboxTenantMigration : ICodeMigration {
    /// <inheritdoc />
    public string Version => "2";

    /// <inheritdoc />
    public string Description => "Record the tenant of an outbox message";

    /// <inheritdoc />
    public Task ExecuteAsync(MigrationStepContext context, CancellationToken cancellationToken) {
        ArgumentNullException.ThrowIfNull(context);
        StoreDatabase.ThrowUnlessPostgreSql(context.Connection, "The Elarion outbox");
        return context.ExecuteSqlAsync(
            "ALTER TABLE elarion_outbox_messages ADD COLUMN IF NOT EXISTS tenant_id text", cancellationToken);
    }
}
