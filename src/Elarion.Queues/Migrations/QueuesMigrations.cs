using Elarion.Migrations;
using Elarion.Sql.Stores;

namespace Elarion.Queues.Migrations;

/// <summary>The queue's migration stream (ADR-0268, point 1).</summary>
internal static class QueuesMigrations {
    public static readonly MigrationStream Stream = new() {
        Name = "Elarion.Queues",
        HistoryTableName = "elarion_queues_schema_history",
        Scopes = [new MigrationStreamScope(typeof(QueuesMigrations).Assembly, typeof(QueuesMigrations).Namespace)]
    };
}

/// <summary>Version 1: the messages and the workers.</summary>
/// <remarks>
/// A message that may run is in one of two indexes, and a running or a dead one in neither: <c>_due</c> holds those no
/// worker was lost with, <c>_suspect</c> the others, which run in calls of their own. The table turns over completely, so it is
/// vacuumed by a number of dead rows and not by a share of a table that is nearly empty.
/// </remarks>
internal sealed class QueueTablesMigration : ICodeMigration {
    /// <inheritdoc />
    public string Version => "1";

    /// <inheritdoc />
    public string Description => "Create the queue tables";

    /// <inheritdoc />
    public Task ExecuteAsync(MigrationStepContext context, CancellationToken cancellationToken) {
        ArgumentNullException.ThrowIfNull(context);
        StoreDatabase.ThrowUnlessPostgreSql(context.Connection, "The Elarion queue");
        return context.ExecuteSqlAsync(
            """
            CREATE TABLE IF NOT EXISTS elarion_queue_messages (
                id uuid NOT NULL,
                name character varying(128) NOT NULL,
                body text NOT NULL,
                state character varying(8) NOT NULL,
                due_on_utc timestamp with time zone NOT NULL,
                attempt integer NOT NULL,
                losses integer NOT NULL,
                worker_id uuid,
                enqueued_on_utc timestamp with time zone NOT NULL,
                error text,
                CONSTRAINT pk_elarion_queue_messages PRIMARY KEY (id)
            ) WITH (fillfactor = 80, autovacuum_vacuum_scale_factor = 0, autovacuum_vacuum_threshold = 5000,
                    autovacuum_analyze_scale_factor = 0, autovacuum_analyze_threshold = 5000);
            CREATE INDEX IF NOT EXISTS ix_elarion_queue_messages_due
                ON elarion_queue_messages (name, due_on_utc, id) WHERE state = 'waiting' AND losses = 0;
            CREATE INDEX IF NOT EXISTS ix_elarion_queue_messages_suspect
                ON elarion_queue_messages (name, due_on_utc, id) WHERE state = 'waiting' AND losses > 0;
            CREATE INDEX IF NOT EXISTS ix_elarion_queue_messages_worker
                ON elarion_queue_messages (worker_id) WHERE state = 'running';
            CREATE TABLE IF NOT EXISTS elarion_queue_workers (
                id uuid NOT NULL,
                node text NOT NULL,
                lease_until timestamp with time zone NOT NULL,
                CONSTRAINT pk_elarion_queue_workers PRIMARY KEY (id)
            );
            """, cancellationToken);
    }
}
