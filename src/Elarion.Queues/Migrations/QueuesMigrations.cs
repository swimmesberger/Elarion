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

/// <summary>Version 1: the messages, the workers, and the order of the messages of a key.</summary>
/// <remarks>
/// <para>
/// A message that may run is in one of two indexes, and any other in neither: <c>_due</c> holds those no worker was lost
/// with, <c>_suspect</c> the others, which run in calls of their own. The table turns over completely, so it is vacuumed by a
/// number of dead rows and not by a share of a table that is nearly empty.
/// </para>
/// <para>
/// <b>The order of a key.</b> <c>order_no</c> is null for a message without an order. A statement that wants a place writes
/// zero, and the trigger <c>…_take_place</c> gives it the next number under a transaction lock of the key, so two sends of one
/// key commit in the order of their numbers. It is <c>blocked</c> while another one holds a place before it. A message gives
/// its place up when it is deleted, or dead where the key goes on, and <c>…_free_next</c> lets the next one wait. The
/// functions are volatile, so each of their statements reads what committed while they waited for the lock. Only a
/// transaction above read committed keeps an old snapshot: its message is always blocked, and its end may miss the next
/// one. The worker frees those (<see cref="MessageOrder"/>).
/// </para>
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
        return context.ExecuteSqlAsync(PostgreSql("elarion_queue_messages", "elarion_queue_workers"), cancellationToken);
    }

    // The functions name the table they fire on, so they work in any schema.
    private static string PostgreSql(string messages, string workers) {
        return $"""
                CREATE TABLE IF NOT EXISTS {messages} (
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
                    key text,
                    order_no bigint,
                    order_continues boolean NOT NULL,
                    one_waiting boolean NOT NULL,
                    CONSTRAINT pk_{messages} PRIMARY KEY (id)
                ) WITH (fillfactor = 80, autovacuum_vacuum_scale_factor = 0, autovacuum_vacuum_threshold = 5000,
                        autovacuum_analyze_scale_factor = 0, autovacuum_analyze_threshold = 5000);
                CREATE INDEX IF NOT EXISTS ix_{messages}_due
                    ON {messages} (name, due_on_utc, id) WHERE state = 'waiting' AND losses = 0;
                CREATE INDEX IF NOT EXISTS ix_{messages}_suspect
                    ON {messages} (name, due_on_utc, id) WHERE state = 'waiting' AND losses > 0;
                CREATE INDEX IF NOT EXISTS ix_{messages}_worker
                    ON {messages} (worker_id) WHERE state = 'running';
                CREATE INDEX IF NOT EXISTS ix_{messages}_key
                    ON {messages} (key, state) WHERE key IS NOT NULL;
                CREATE UNIQUE INDEX IF NOT EXISTS ux_{messages}_one_waiting
                    ON {messages} (name, coalesce(key, '')) WHERE state = 'waiting' AND one_waiting;
                CREATE UNIQUE INDEX IF NOT EXISTS ux_{messages}_order
                    ON {messages} (key, order_no) WHERE order_no > 0;
                CREATE SEQUENCE IF NOT EXISTS {messages}_order_seq;

                CREATE OR REPLACE FUNCTION {messages}_take_place() RETURNS trigger LANGUAGE plpgsql VOLATILE AS $take$
                DECLARE
                    blocked boolean;
                BEGIN
                    PERFORM pg_advisory_xact_lock(
                        hashtextextended(TG_TABLE_SCHEMA || '.' || TG_TABLE_NAME || '.order:' || NEW.key, 0));
                    NEW.order_no := nextval(format('%I.%I', TG_TABLE_SCHEMA, TG_TABLE_NAME || '_order_seq')::regclass);
                    blocked := current_setting('transaction_isolation') NOT IN ('read committed', 'read uncommitted');
                    IF NOT blocked THEN
                        EXECUTE format('SELECT EXISTS (SELECT 1 FROM %I.%I WHERE key = $1 AND order_no > 0)',
                            TG_TABLE_SCHEMA, TG_TABLE_NAME)
                            INTO blocked USING NEW.key;
                    END IF;
                    IF blocked THEN
                        NEW.state := 'blocked';
                    END IF;
                    RETURN NEW;
                END
                $take$;

                CREATE OR REPLACE FUNCTION {messages}_give_place() RETURNS trigger LANGUAGE plpgsql VOLATILE AS $give$
                BEGIN
                    PERFORM pg_advisory_xact_lock(
                        hashtextextended(TG_TABLE_SCHEMA || '.' || TG_TABLE_NAME || '.order:' || NEW.key, 0));
                    NEW.order_no := -OLD.order_no;
                    RETURN NEW;
                END
                $give$;

                CREATE OR REPLACE FUNCTION {messages}_free_next() RETURNS trigger LANGUAGE plpgsql VOLATILE AS $free$
                BEGIN
                    PERFORM pg_advisory_xact_lock(
                        hashtextextended(TG_TABLE_SCHEMA || '.' || TG_TABLE_NAME || '.order:' || OLD.key, 0));
                    EXECUTE format(
                        'UPDATE %1$I.%2$I SET state = ''waiting'' WHERE state = ''blocked'' AND id = ('
                        '    SELECT id FROM %1$I.%2$I WHERE id = ('
                        '        SELECT id FROM %1$I.%2$I WHERE key = $1 AND order_no > 0 ORDER BY order_no LIMIT 1)'
                        '    FOR NO KEY UPDATE SKIP LOCKED)',
                        TG_TABLE_SCHEMA, TG_TABLE_NAME)
                        USING OLD.key;
                    RETURN NULL;
                END
                $free$;

                CREATE OR REPLACE TRIGGER tr_{messages}_take_place_insert BEFORE INSERT ON {messages} FOR EACH ROW
                    WHEN (NEW.order_no = 0) EXECUTE FUNCTION {messages}_take_place();
                CREATE OR REPLACE TRIGGER tr_{messages}_take_place BEFORE UPDATE OF order_no ON {messages} FOR EACH ROW
                    WHEN (NEW.order_no = 0) EXECUTE FUNCTION {messages}_take_place();
                CREATE OR REPLACE TRIGGER tr_{messages}_give_place BEFORE UPDATE OF state ON {messages} FOR EACH ROW
                    WHEN (OLD.order_no > 0 AND NEW.state = 'dead' AND NEW.order_continues)
                    EXECUTE FUNCTION {messages}_give_place();
                CREATE OR REPLACE TRIGGER tr_{messages}_free_next AFTER UPDATE OF state ON {messages} FOR EACH ROW
                    WHEN (OLD.order_no > 0 AND NEW.order_no < 0) EXECUTE FUNCTION {messages}_free_next();
                CREATE OR REPLACE TRIGGER tr_{messages}_free_next_delete AFTER DELETE ON {messages} FOR EACH ROW
                    WHEN (OLD.order_no > 0) EXECUTE FUNCTION {messages}_free_next();

                CREATE TABLE IF NOT EXISTS {workers} (
                    id uuid NOT NULL,
                    node text NOT NULL,
                    lease_until timestamp with time zone NOT NULL,
                    CONSTRAINT pk_{workers} PRIMARY KEY (id)
                );
                """;
    }
}
