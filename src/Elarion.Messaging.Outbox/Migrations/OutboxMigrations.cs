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
/// and index names are the ones that mapping produced with its defaults. The claim index it creates,
/// <c>ix_elarion_outbox_messages_claim</c>, cannot give the claim its order; <see cref="OutboxDueIndexMigration"/>
/// replaces it.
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

/// <summary>
/// Version 3 of the outbox stream: indexes the pending rows in queue order, <c>(occurred_on_utc, id)</c>, as
/// <c>ix_elarion_outbox_messages_due</c>, and drops the claim index of version 1. The claim orders by time and id and
/// filters the role (<c>target_role IS NULL</c>, or that or one of the held roles), so an index that starts with the
/// role cannot give it that order: with the old index every claim read and sorted the whole backlog. With this one a
/// claim reads the pending rows in order and stops after its batch. Nothing else read the old index (the purge has its
/// own).
/// </summary>
internal sealed class OutboxDueIndexMigration : ICodeMigration {
    /// <inheritdoc />
    public string Version => "3";

    /// <inheritdoc />
    public string Description => "Index the pending outbox messages in queue order";

    /// <inheritdoc />
    public Task ExecuteAsync(MigrationStepContext context, CancellationToken cancellationToken) {
        ArgumentNullException.ThrowIfNull(context);
        StoreDatabase.ThrowUnlessPostgreSql(context.Connection, "The Elarion outbox");
        return context.ExecuteSqlAsync(
            """
            CREATE INDEX IF NOT EXISTS ix_elarion_outbox_messages_due
                ON elarion_outbox_messages (occurred_on_utc, id) WHERE processed_on_utc IS NULL;
            DROP INDEX IF EXISTS ix_elarion_outbox_messages_claim;
            """,
            cancellationToken);
    }
}
