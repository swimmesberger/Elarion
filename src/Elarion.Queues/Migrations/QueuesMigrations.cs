using Elarion.Migrations;
using Elarion.TenantColumns;
using Elarion.WorkerStores;

namespace Elarion.Queues.Migrations;

/// <summary>The queue's migration stream (ADR-0275, point 1).</summary>
internal static class QueuesMigrations {
    public static readonly MigrationStream Stream = new() {
        Name = "Elarion.Queues",
        HistoryTableName = "elarion_queues_schema_history",
        Scopes = [new MigrationStreamScope(typeof(QueuesMigrations).Assembly, typeof(QueuesMigrations).Namespace)]
    };

    /// <summary>The tables under these names, on the database of the step.</summary>
    public static string Tables(MigrationStepContext context, string messages, string workers, string states) {
        return StoreDialect.Of(context.Connection, "The Elarion queue").IsPostgreSql
            ? PostgreSql(messages, workers, states)
            : Sqlite(messages, workers, states);
    }

    /// <summary>What version 2 adds to the messages, on the database of the step.</summary>
    public static string Expiry(MigrationStepContext context, string messages) {
        var isPostgreSql = StoreDialect.Of(context.Connection, "The Elarion queue").IsPostgreSql;
        // Indexes of what waits with an expiry and of what is taken: a queue without either pays for none.
        var indexes = $"""
                       CREATE INDEX IF NOT EXISTS ix_{messages}_expires
                           ON {messages} (expires_on_utc) WHERE expires_on_utc IS NOT NULL AND state IN ('waiting', 'blocked');
                       CREATE INDEX IF NOT EXISTS ix_{messages}_taken
                           ON {messages} (taken_until) WHERE taken_by IS NOT NULL;
                       CREATE UNIQUE INDEX IF NOT EXISTS ux_{messages}_taken_key
                           ON {messages} (key) WHERE taken_by IS NOT NULL AND key IS NOT NULL;
                       """;
        return isPostgreSql
            ? $"""
               ALTER TABLE {messages}
                   ADD COLUMN IF NOT EXISTS expires_on_utc timestamp with time zone,
                   ADD COLUMN IF NOT EXISTS taken_by text,
                   ADD COLUMN IF NOT EXISTS taken_until timestamp with time zone;
               {indexes}
               """
            : $"""
               ALTER TABLE {messages} ADD COLUMN expires_on_utc TEXT;
               ALTER TABLE {messages} ADD COLUMN taken_by TEXT;
               ALTER TABLE {messages} ADD COLUMN taken_until TEXT;
               {indexes}
               """;
    }

    /// <summary>What version 3 adds to the messages, on the database of the step.</summary>
    public static string Unreadable(MigrationStepContext context, string messages) {
        return StoreDialect.Of(context.Connection, "The Elarion queue").IsPostgreSql
            ? $"ALTER TABLE {messages} ADD COLUMN IF NOT EXISTS unreadable_since_utc timestamp with time zone;"
            : $"ALTER TABLE {messages} ADD COLUMN unreadable_since_utc TEXT;";
    }

    /// <summary>What version 4 adds, on the database of the step.</summary>
    public static string Keys(MigrationStepContext context, string keys) {
        return StoreDialect.Of(context.Connection, "The Elarion queue").IsPostgreSql
            ? $"""
               CREATE TABLE IF NOT EXISTS {keys} (
                   queue character varying(128) NOT NULL,
                   key text NOT NULL,
                   held_until timestamp with time zone NOT NULL,
                   hold_reason text,
                   CONSTRAINT pk_{keys} PRIMARY KEY (queue, key)
               );
               """
            : $"""
               CREATE TABLE IF NOT EXISTS {keys} (
                   queue TEXT NOT NULL,
                   key TEXT NOT NULL,
                   held_until TEXT NOT NULL,
                   hold_reason TEXT,
                   CONSTRAINT pk_{keys} PRIMARY KEY (queue, key)
               );
               """;
    }

    /// <summary>
    /// What version 5 does: no message names a tenant (ADR-0327), so its key loses the tenant it began with (behind the name of
    /// its queue for what a journal's consumer failed at), and one of a name and a key waits in the whole store.
    /// </summary>
    public static async Task WithoutTenantAsync(MigrationStepContext context, string messages, CancellationToken cancellationToken) {
        await TenantColumn.ThrowIfSharedAsync(context, messages, cancellationToken).ConfigureAwait(false);
        await context.ExecuteSqlAsync(
            $"""
             DROP INDEX ux_{messages}_one_waiting;
             UPDATE {messages} SET key = CASE
                     WHEN substr(key, 1, length(tenant_id) + 1) = tenant_id || '/' THEN substr(key, length(tenant_id) + 2)
                     ELSE name || ':' || substr(key, length(name) + length(tenant_id) + 3) END
                 WHERE key IS NOT NULL AND tenant_id IS NOT NULL
                       AND (substr(key, 1, length(tenant_id) + 1) = tenant_id || '/'
                            OR substr(key, 1, length(name) + length(tenant_id) + 2) = name || ':' || tenant_id || '/');
             ALTER TABLE {messages} DROP COLUMN tenant_id;
             CREATE UNIQUE INDEX ux_{messages}_one_waiting
                 ON {messages} (name, coalesce(key, '')) WHERE state = 'waiting' AND one_waiting;
             """, cancellationToken).ConfigureAwait(false);
    }

    // The functions name the table they fire on, so they work in any schema.
    private static string PostgreSql(string messages, string workers, string states) {
        return $"""
                CREATE TABLE IF NOT EXISTS {messages} (
                    id uuid NOT NULL,
                    name character varying(160) NOT NULL,
                    queue character varying(128) NOT NULL,
                    body text NOT NULL,
                    state character varying(8) NOT NULL,
                    due_on_utc timestamp with time zone NOT NULL,
                    attempt integer NOT NULL,
                    losses integer NOT NULL,
                    worker_id uuid,
                    call_no integer,
                    enqueued_on_utc timestamp with time zone NOT NULL,
                    error text,
                    key text,
                    order_no bigint,
                    order_continues boolean NOT NULL,
                    one_waiting boolean NOT NULL,
                    cancel_requested boolean NOT NULL DEFAULT false,
                    started_on_utc timestamp with time zone,
                    postponed_count integer,
                    postponed_ms bigint,
                    postponed_reason text,
                    role character varying(200),
                    tenant_id text,
                    trace_parent character varying(55),
                    CONSTRAINT pk_{messages} PRIMARY KEY (id)
                ) WITH (fillfactor = 80, autovacuum_vacuum_scale_factor = 0, autovacuum_vacuum_threshold = 5000,
                        autovacuum_analyze_scale_factor = 0, autovacuum_analyze_threshold = 5000);
                CREATE INDEX IF NOT EXISTS ix_{messages}_due
                    ON {messages} (queue, due_on_utc, id) WHERE state = 'waiting' AND losses = 0;
                CREATE INDEX IF NOT EXISTS ix_{messages}_suspect
                    ON {messages} (queue, due_on_utc, id) WHERE state = 'waiting' AND losses > 0;
                CREATE INDEX IF NOT EXISTS ix_{messages}_worker
                    ON {messages} (worker_id) WHERE state = 'running';
                CREATE INDEX IF NOT EXISTS ix_{messages}_key
                    ON {messages} (key, state) WHERE key IS NOT NULL;
                CREATE UNIQUE INDEX IF NOT EXISTS ux_{messages}_one_waiting
                    ON {messages} (coalesce(tenant_id, ''), name, coalesce(key, '')) WHERE state = 'waiting' AND one_waiting;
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

                CREATE TABLE IF NOT EXISTS {states} (
                    queue character varying(128) NOT NULL,
                    paused_on_utc timestamp with time zone,
                    pause_note text,
                    held_until timestamp with time zone,
                    hold_reason text,
                    CONSTRAINT pk_{states} PRIMARY KEY (queue)
                );
                """;
    }

    // One writer at a time, so no lock of a key is needed, and a statement of a trigger sees what the last one committed.
    private static string Sqlite(string messages, string workers, string states) {
        var take = $"""
                    UPDATE {messages} SET
                        state = CASE WHEN EXISTS (SELECT 1 FROM {messages} p WHERE p.key = NEW.key AND p.order_no > 0) THEN 'blocked' ELSE state END,
                        order_no = (SELECT coalesce(max(abs(p.order_no)), 0) + 1 FROM {messages} p WHERE p.key = NEW.key)
                    WHERE id = NEW.id;
                    """;
        var free = $"""
                    UPDATE {messages} SET state = 'waiting' WHERE state = 'blocked' AND id = (
                        SELECT p.id FROM {messages} p WHERE p.key = OLD.key AND p.order_no > 0 ORDER BY p.order_no LIMIT 1);
                    """;
        return $"""
                CREATE TABLE IF NOT EXISTS {messages} (
                    id TEXT NOT NULL,
                    name TEXT NOT NULL,
                    queue TEXT NOT NULL,
                    body TEXT NOT NULL,
                    state TEXT NOT NULL,
                    due_on_utc TEXT NOT NULL,
                    attempt INTEGER NOT NULL,
                    losses INTEGER NOT NULL,
                    worker_id TEXT,
                    call_no INTEGER,
                    enqueued_on_utc TEXT NOT NULL,
                    error TEXT,
                    key TEXT,
                    order_no INTEGER,
                    order_continues INTEGER NOT NULL,
                    one_waiting INTEGER NOT NULL,
                    cancel_requested INTEGER NOT NULL DEFAULT 0,
                    started_on_utc TEXT,
                    postponed_count INTEGER,
                    postponed_ms INTEGER,
                    postponed_reason TEXT,
                    role TEXT,
                    tenant_id TEXT,
                    trace_parent TEXT,
                    CONSTRAINT pk_{messages} PRIMARY KEY (id)
                );
                CREATE INDEX IF NOT EXISTS ix_{messages}_due
                    ON {messages} (queue, due_on_utc, id) WHERE state = 'waiting';
                CREATE INDEX IF NOT EXISTS ix_{messages}_worker
                    ON {messages} (worker_id) WHERE state = 'running';
                CREATE INDEX IF NOT EXISTS ix_{messages}_key
                    ON {messages} (key, state) WHERE key IS NOT NULL;
                CREATE UNIQUE INDEX IF NOT EXISTS ux_{messages}_one_waiting
                    ON {messages} (coalesce(tenant_id, ''), name, coalesce(key, '')) WHERE state = 'waiting' AND one_waiting;
                CREATE UNIQUE INDEX IF NOT EXISTS ux_{messages}_order
                    ON {messages} (key, order_no) WHERE order_no > 0;

                CREATE TRIGGER IF NOT EXISTS tr_{messages}_take_place_insert AFTER INSERT ON {messages} WHEN NEW.order_no = 0
                BEGIN
                    {take}
                END;
                CREATE TRIGGER IF NOT EXISTS tr_{messages}_take_place AFTER UPDATE OF order_no ON {messages} WHEN NEW.order_no = 0
                BEGIN
                    {take}
                END;
                CREATE TRIGGER IF NOT EXISTS tr_{messages}_give_place AFTER UPDATE OF state ON {messages}
                WHEN OLD.order_no > 0 AND NEW.state = 'dead' AND NEW.order_continues
                BEGIN
                    UPDATE {messages} SET order_no = -OLD.order_no WHERE id = NEW.id;
                    {free}
                END;
                CREATE TRIGGER IF NOT EXISTS tr_{messages}_free_next_delete AFTER DELETE ON {messages} WHEN OLD.order_no > 0
                BEGIN
                    {free}
                END;

                CREATE TABLE IF NOT EXISTS {workers} (
                    id TEXT NOT NULL,
                    node TEXT NOT NULL,
                    lease_until TEXT NOT NULL,
                    CONSTRAINT pk_{workers} PRIMARY KEY (id)
                );

                CREATE TABLE IF NOT EXISTS {states} (
                    queue TEXT NOT NULL,
                    paused_on_utc TEXT,
                    pause_note TEXT,
                    held_until TEXT,
                    hold_reason TEXT,
                    CONSTRAINT pk_{states} PRIMARY KEY (queue)
                );
                """;
    }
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
        return context.ExecuteSqlAsync(QueuesMigrations.Tables(context, QueueTables.Messages, QueueTables.Workers, QueueTables.States),
            cancellationToken);
    }
}

/// <summary>Version 2: until when a message may begin, and who outside the application has it until when (ADR-0291).</summary>
/// <remarks>
/// A message a consumer outside has is <c>running</c> with <c>taken_by</c> and without a <c>worker_id</c>. The unique index is what
/// keeps two transactions above read committed from taking two messages of one key: neither sees what the other did.
/// </remarks>
internal sealed class QueueExpiryMigration : ICodeMigration {
    /// <inheritdoc />
    public string Version => "2";

    /// <inheritdoc />
    public string Description => "Let messages expire and be taken from outside";

    /// <inheritdoc />
    public Task ExecuteAsync(MigrationStepContext context, CancellationToken cancellationToken) {
        ArgumentNullException.ThrowIfNull(context);
        return context.ExecuteSqlAsync(QueuesMigrations.Expiry(context, QueueTables.Messages), cancellationToken);
    }
}

/// <summary>Version 3: since when no node could read a message (ADR-0315).</summary>
/// <remarks>A node of the build before does not know the column, and sends and ends messages beside it as before.</remarks>
internal sealed class QueueUnreadableMigration : ICodeMigration {
    /// <inheritdoc />
    public string Version => "3";

    /// <inheritdoc />
    public string Description => "Let messages a node cannot read wait for one that can";

    /// <inheritdoc />
    public Task ExecuteAsync(MigrationStepContext context, CancellationToken cancellationToken) {
        ArgumentNullException.ThrowIfNull(context);
        return context.ExecuteSqlAsync(QueuesMigrations.Unreadable(context, QueueTables.Messages), cancellationToken);
    }
}

/// <summary>Version 4: the keys that are held until a time (ADR-0314).</summary>
internal sealed class QueueKeysMigration : ICodeMigration {
    /// <inheritdoc />
    public string Version => "4";

    /// <inheritdoc />
    public string Description => "Let one key of a queue be held";

    /// <inheritdoc />
    public Task ExecuteAsync(MigrationStepContext context, CancellationToken cancellationToken) {
        ArgumentNullException.ThrowIfNull(context);
        return context.ExecuteSqlAsync(QueuesMigrations.Keys(context, QueueTables.Keys), cancellationToken);
    }
}

/// <summary>Version 5: a message is in the store of its tenant, so no row names one (ADR-0327).</summary>
internal sealed class QueueWithoutTenantMigration : ICodeMigration {
    /// <inheritdoc />
    public string Version => "5";

    /// <inheritdoc />
    public string Description => "Drop the tenant of a message";

    /// <inheritdoc />
    public Task ExecuteAsync(MigrationStepContext context, CancellationToken cancellationToken) {
        ArgumentNullException.ThrowIfNull(context);
        return QueuesMigrations.WithoutTenantAsync(context, QueueTables.Messages, cancellationToken);
    }
}
