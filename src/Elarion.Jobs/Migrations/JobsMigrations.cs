using Elarion.Migrations;
using Elarion.Sql.Stores;

namespace Elarion.Jobs.Migrations;

/// <summary>
/// The job store's migration stream (ADR-0143, ADR-0145): the steps that create and change the job tables, with a
/// version sequence and a history of their own, <c>elarion_jobs_schema_history</c>, where the connection points. The
/// tables sit beside it, in the application's schema.
/// </summary>
internal static class JobsMigrations {
    /// <summary>The store, as messages name it.</summary>
    public const string StoreName = "The Elarion job store";

    /// <summary>The stream, registered once by <c>AddElarionJobs</c>.</summary>
    public static readonly MigrationStream Stream = new() {
        Name = "Elarion.Jobs",
        HistoryTableName = "elarion_jobs_schema_history",
        Scopes = [new MigrationStreamScope(typeof(JobsMigrations).Assembly, typeof(JobsMigrations).Namespace)]
    };
}

/// <summary>
/// Version 1 of the job stream: creates <c>elarion_jobs</c> and <c>elarion_job_workers</c> with their indexes, on
/// PostgreSQL or SQLite, each only when it is missing.
/// </summary>
/// <remarks>
/// <para>
/// The indexes hold the store's rules where a claim or an enqueue alone could not: one running job per key
/// (<c>ux_elarion_jobs_running_key</c>, the second line behind the claim's lock, across the tenants of one database as
/// <c>[Exclusive]</c> holds), and one waiting job per tenant, name and key of a job under <c>Keep</c>, <c>Replace</c> or
/// <c>Merge</c> (<c>ux_elarion_jobs_single_waiting</c>), whose tenant and key are compared with <c>coalesce</c> so a job
/// without a tenant or a key has one waiting job per name. The others serve the claim
/// (waiting rows by queue and due time), the sweep (running rows by worker) and the purge (ended rows by end).
/// </para>
/// <para>
/// The lease is the worker's row, never the job's: a transactional job writes its own row to finish, and a lease
/// renewed on that row would make it fail under repeatable read or serializable (ADR-0221).
/// </para>
/// </remarks>
internal sealed class JobsTableMigration : ICodeMigration {
    /// <inheritdoc />
    public string Version => "1";

    /// <inheritdoc />
    public string Description => "Create the job tables";

    /// <inheritdoc />
    public Task ExecuteAsync(MigrationStepContext context, CancellationToken cancellationToken) {
        ArgumentNullException.ThrowIfNull(context);
        var sql = StoreDatabase.PostgreSqlOrSqlite(context.Connection, JobsMigrations.StoreName) switch {
            StoreProvider.PostgreSql =>
                """
                CREATE TABLE IF NOT EXISTS elarion_jobs (
                    id uuid NOT NULL,
                    name character varying(128) NOT NULL,
                    job_key text,
                    queue character varying(128) NOT NULL,
                    command text NOT NULL,
                    state character varying(16) NOT NULL,
                    single_waiting boolean NOT NULL,
                    due_on_utc timestamp with time zone NOT NULL,
                    attempt integer NOT NULL,
                    failures integer NOT NULL,
                    losses integer NOT NULL,
                    worker_id uuid,
                    cancel_requested boolean NOT NULL,
                    enqueued_on_utc timestamp with time zone NOT NULL,
                    started_on_utc timestamp with time zone,
                    ended_on_utc timestamp with time zone,
                    error text,
                    trace_parent character varying(55),
                    enqueued_by text,
                    tenant_id text,
                    CONSTRAINT pk_elarion_jobs PRIMARY KEY (id)
                );
                CREATE INDEX IF NOT EXISTS ix_elarion_jobs_due
                    ON elarion_jobs (queue, due_on_utc, id) WHERE state = 'waiting';
                CREATE UNIQUE INDEX IF NOT EXISTS ux_elarion_jobs_running_key
                    ON elarion_jobs (job_key) WHERE state = 'running' AND job_key IS NOT NULL;
                CREATE UNIQUE INDEX IF NOT EXISTS ux_elarion_jobs_single_waiting
                    ON elarion_jobs (coalesce(tenant_id, ''), name, coalesce(job_key, '')) WHERE state = 'waiting' AND single_waiting;
                CREATE INDEX IF NOT EXISTS ix_elarion_jobs_worker
                    ON elarion_jobs (worker_id) WHERE state = 'running';
                CREATE INDEX IF NOT EXISTS ix_elarion_jobs_ended
                    ON elarion_jobs (ended_on_utc) WHERE ended_on_utc IS NOT NULL;
                CREATE TABLE IF NOT EXISTS elarion_job_workers (
                    id uuid NOT NULL,
                    node text NOT NULL,
                    started_on_utc timestamp with time zone NOT NULL,
                    lease_until timestamp with time zone NOT NULL,
                    suspected_on timestamp with time zone,
                    CONSTRAINT pk_elarion_job_workers PRIMARY KEY (id)
                );
                """,
            _ =>
                """
                CREATE TABLE IF NOT EXISTS "elarion_jobs" (
                    "id" TEXT NOT NULL,
                    "name" TEXT NOT NULL,
                    "job_key" TEXT NULL,
                    "queue" TEXT NOT NULL,
                    "command" TEXT NOT NULL,
                    "state" TEXT NOT NULL,
                    "single_waiting" INTEGER NOT NULL,
                    "due_on_utc" TEXT NOT NULL,
                    "attempt" INTEGER NOT NULL,
                    "failures" INTEGER NOT NULL,
                    "losses" INTEGER NOT NULL,
                    "worker_id" TEXT NULL,
                    "cancel_requested" INTEGER NOT NULL,
                    "enqueued_on_utc" TEXT NOT NULL,
                    "started_on_utc" TEXT NULL,
                    "ended_on_utc" TEXT NULL,
                    "error" TEXT NULL,
                    "trace_parent" TEXT NULL,
                    "enqueued_by" TEXT NULL,
                    "tenant_id" TEXT NULL,
                    CONSTRAINT "pk_elarion_jobs" PRIMARY KEY ("id")
                );
                CREATE INDEX IF NOT EXISTS ix_elarion_jobs_due
                    ON elarion_jobs (queue, due_on_utc, id) WHERE state = 'waiting';
                CREATE UNIQUE INDEX IF NOT EXISTS ux_elarion_jobs_running_key
                    ON elarion_jobs (job_key) WHERE state = 'running' AND job_key IS NOT NULL;
                CREATE UNIQUE INDEX IF NOT EXISTS ux_elarion_jobs_single_waiting
                    ON elarion_jobs (coalesce(tenant_id, ''), name, coalesce(job_key, '')) WHERE state = 'waiting' AND single_waiting;
                CREATE INDEX IF NOT EXISTS ix_elarion_jobs_worker
                    ON elarion_jobs (worker_id) WHERE state = 'running';
                CREATE INDEX IF NOT EXISTS ix_elarion_jobs_ended
                    ON elarion_jobs (ended_on_utc) WHERE ended_on_utc IS NOT NULL;
                CREATE TABLE IF NOT EXISTS "elarion_job_workers" (
                    "id" TEXT NOT NULL,
                    "node" TEXT NOT NULL,
                    "started_on_utc" TEXT NOT NULL,
                    "lease_until" TEXT NOT NULL,
                    "suspected_on" TEXT NULL,
                    CONSTRAINT "pk_elarion_job_workers" PRIMARY KEY ("id")
                );
                """
        };
        return context.ExecuteSqlAsync(sql, cancellationToken);
    }
}

/// <summary>
/// Version 2 of the job stream (spec 0069): <c>elarion_job_schedules</c>, one row per schedule, and on
/// <c>elarion_jobs</c> the time a schedule's run was planned for and the schedule that enqueued it.
/// </summary>
/// <remarks>
/// <para>
/// A schedule's row holds no next time, only <c>handled_until</c>, the time up to which its times are handled, so nodes
/// with different definitions never overwrite each other's next time. <c>last_job_id</c> is the job it last enqueued,
/// which a time that comes due while the job waits is covered by. <c>renamed_to</c> makes the row of a renamed job's
/// former name a forwarding row, which a node of the former version follows to the row under the new name.
/// </para>
/// <para>
/// <c>ix_elarion_jobs_schedule</c> serves the purge, which keeps the last twenty succeeded runs of each schedule. On
/// SQLite the columns are added without <c>IF NOT EXISTS</c>, which it does not have; the history runs the step once.
/// </para>
/// </remarks>
internal sealed class JobSchedulesMigration : ICodeMigration {
    /// <inheritdoc />
    public string Version => "2";

    /// <inheritdoc />
    public string Description => "Create the schedule table";

    /// <inheritdoc />
    public Task ExecuteAsync(MigrationStepContext context, CancellationToken cancellationToken) {
        ArgumentNullException.ThrowIfNull(context);
        var sql = StoreDatabase.PostgreSqlOrSqlite(context.Connection, JobsMigrations.StoreName) switch {
            StoreProvider.PostgreSql =>
                """
                CREATE TABLE IF NOT EXISTS elarion_job_schedules (
                    name character varying(128) NOT NULL,
                    handled_until timestamp with time zone NOT NULL,
                    last_job_id uuid,
                    paused_on_utc timestamp with time zone,
                    pause_note text,
                    renamed_to character varying(128),
                    CONSTRAINT pk_elarion_job_schedules PRIMARY KEY (name)
                );
                ALTER TABLE elarion_jobs ADD COLUMN IF NOT EXISTS planned_for timestamp with time zone;
                ALTER TABLE elarion_jobs ADD COLUMN IF NOT EXISTS schedule_name character varying(128);
                CREATE INDEX IF NOT EXISTS ix_elarion_jobs_schedule
                    ON elarion_jobs (schedule_name, ended_on_utc) WHERE schedule_name IS NOT NULL AND state = 'succeeded';
                """,
            _ =>
                """
                CREATE TABLE IF NOT EXISTS "elarion_job_schedules" (
                    "name" TEXT NOT NULL,
                    "handled_until" TEXT NOT NULL,
                    "last_job_id" TEXT NULL,
                    "paused_on_utc" TEXT NULL,
                    "pause_note" TEXT NULL,
                    "renamed_to" TEXT NULL,
                    CONSTRAINT "pk_elarion_job_schedules" PRIMARY KEY ("name")
                );
                ALTER TABLE "elarion_jobs" ADD COLUMN "planned_for" TEXT NULL;
                ALTER TABLE "elarion_jobs" ADD COLUMN "schedule_name" TEXT NULL;
                CREATE INDEX IF NOT EXISTS ix_elarion_jobs_schedule
                    ON elarion_jobs (schedule_name, ended_on_utc) WHERE schedule_name IS NOT NULL AND state = 'succeeded';
                """
        };
        return context.ExecuteSqlAsync(sql, cancellationToken);
    }
}

/// <summary>
/// Version 3 of the job stream (spec 0073): <c>elarion_job_once</c>, the once-keys of enqueues, one row per tenant, job
/// name and key that points to the job that took the enqueue.
/// </summary>
/// <remarks>
/// <para>
/// An enqueue with a once-key writes its rows first, one for the job's name and one for each former name, so the primary
/// key decides between enqueues of the same key, also of an old and a new node across a rename. The tenant is
/// <c>''</c> for a job of no tenant, so it can be part of the primary key.
/// </para>
/// <para>
/// The reference to the job is checked when the transaction commits (<c>DEFERRABLE INITIALLY DEFERRED</c>): the key is
/// written before the job, and a job that was kept, replaced or merged into has another id than the new row. It deletes
/// the keys with their job, so the purge of ended jobs takes them along; <c>ix_elarion_job_once_job</c> serves that
/// delete. SQLite has the same reference, but enforces it only on a connection with foreign keys on, the default of the
/// library Microsoft.Data.Sqlite bundles that a connection string can switch off; a trigger deletes the keys of a deleted
/// job there in any case.
/// </para>
/// </remarks>
internal sealed class JobOnceMigration : ICodeMigration {
    /// <inheritdoc />
    public string Version => "3";

    /// <inheritdoc />
    public string Description => "Create the once-key table";

    /// <inheritdoc />
    public Task ExecuteAsync(MigrationStepContext context, CancellationToken cancellationToken) {
        ArgumentNullException.ThrowIfNull(context);
        var sql = StoreDatabase.PostgreSqlOrSqlite(context.Connection, JobsMigrations.StoreName) switch {
            StoreProvider.PostgreSql =>
                """
                CREATE TABLE IF NOT EXISTS elarion_job_once (
                    tenant_id text NOT NULL DEFAULT '',
                    name character varying(128) NOT NULL,
                    once_key text NOT NULL,
                    job_id uuid NOT NULL,
                    CONSTRAINT pk_elarion_job_once PRIMARY KEY (tenant_id, name, once_key),
                    CONSTRAINT fk_elarion_job_once_job FOREIGN KEY (job_id) REFERENCES elarion_jobs (id)
                        ON DELETE CASCADE DEFERRABLE INITIALLY DEFERRED
                );
                CREATE INDEX IF NOT EXISTS ix_elarion_job_once_job ON elarion_job_once (job_id);
                """,
            _ =>
                """
                CREATE TABLE IF NOT EXISTS "elarion_job_once" (
                    "tenant_id" TEXT NOT NULL DEFAULT '',
                    "name" TEXT NOT NULL,
                    "once_key" TEXT NOT NULL,
                    "job_id" TEXT NOT NULL,
                    CONSTRAINT "pk_elarion_job_once" PRIMARY KEY ("tenant_id", "name", "once_key"),
                    CONSTRAINT "fk_elarion_job_once_job" FOREIGN KEY ("job_id") REFERENCES "elarion_jobs" ("id")
                        ON DELETE CASCADE DEFERRABLE INITIALLY DEFERRED
                );
                CREATE INDEX IF NOT EXISTS ix_elarion_job_once_job ON elarion_job_once (job_id);
                CREATE TRIGGER IF NOT EXISTS tr_elarion_jobs_delete_once AFTER DELETE ON elarion_jobs
                BEGIN
                    DELETE FROM elarion_job_once WHERE job_id = old.id;
                END;
                """
        };
        return context.ExecuteSqlAsync(sql, cancellationToken);
    }
}

/// <summary>
/// Version 4 of the job stream (spec 0082): <c>ix_elarion_jobs_state</c>, the jobs by state and id, for the Jobs module's
/// list and its changes by filter.
/// </summary>
/// <remarks>
/// <para>
/// The list answers the jobs of a filter newest first, by id, a page at a time (<c>WHERE state = @state … ORDER BY id
/// DESC LIMIT @n</c>, the next page <c>AND id &lt; @last</c>), and a change by filter reads the ids of the jobs it may
/// change the same way, with the states it takes (<c>state IN (…)</c>). The primary key serves a list without a state,
/// where every row is a candidate; with a state it would walk past every job of the other states, the ended jobs of the
/// retention period above all, before the first failed one. This index starts at the state's newest job instead.
/// </para>
/// <para>
/// No index serves the name, the queue, the key or a time range alone: those narrow the rows the state or the primary key
/// gives. The index is not partial, so a statement that binds the state as a parameter can use it on both databases.
/// </para>
/// </remarks>
internal sealed class JobStateIndexMigration : ICodeMigration {
    /// <inheritdoc />
    public string Version => "4";

    /// <inheritdoc />
    public string Description => "Index the jobs by state";

    /// <inheritdoc />
    public Task ExecuteAsync(MigrationStepContext context, CancellationToken cancellationToken) {
        ArgumentNullException.ThrowIfNull(context);
        // The same text on PostgreSQL and SQLite; the provider is still checked, as every step of the stream checks it.
        _ = StoreDatabase.PostgreSqlOrSqlite(context.Connection, JobsMigrations.StoreName);
        return context.ExecuteSqlAsync(
            "CREATE INDEX IF NOT EXISTS ix_elarion_jobs_state ON elarion_jobs (state, id);", cancellationToken);
    }
}

/// <summary>
/// Version 5 of the job stream (spec 0082): <c>elarion_job_queue_pauses</c>, a row per paused queue with the time it was
/// paused and the operator's note.
/// </summary>
/// <remarks>
/// <para>
/// A row means the queue is paused: the claim takes no job of it (<c>NOT EXISTS</c> on the primary key, inside the
/// claim's own statement, so a claim sends no statement more), and a resume deletes the row. The table is small, empty on
/// almost every host, and read only by its primary key. The queue is not a reference to anything: a queue exists where a
/// job names it, and an operator may pause one that only a later build's jobs name.
/// </para>
/// <para>
/// Under a store per tenant every tenant's store has its own table, and the application's own store its
/// <c>elarion_catalog_job_queue_pauses</c> (<see cref="Catalog.JobsCatalogQueuePausesMigration"/>).
/// </para>
/// </remarks>
internal sealed class JobQueuePausesMigration : ICodeMigration {
    /// <inheritdoc />
    public string Version => "5";

    /// <inheritdoc />
    public string Description => "Create the queue pause table";

    /// <inheritdoc />
    public Task ExecuteAsync(MigrationStepContext context, CancellationToken cancellationToken) {
        ArgumentNullException.ThrowIfNull(context);
        return context.ExecuteSqlAsync(Sql(context, "elarion_job_queue_pauses"), cancellationToken);
    }

    /// <summary>The table <paramref name="table"/> on the database of <paramref name="context"/>.</summary>
    internal static string Sql(MigrationStepContext context, string table) {
        return StoreDatabase.PostgreSqlOrSqlite(context.Connection, JobsMigrations.StoreName) switch {
            StoreProvider.PostgreSql =>
                $"""
                 CREATE TABLE IF NOT EXISTS {table} (
                     queue character varying(128) NOT NULL,
                     paused_on_utc timestamp with time zone NOT NULL,
                     pause_note text,
                     CONSTRAINT pk_{table} PRIMARY KEY (queue)
                 );
                 """,
            _ =>
                $"""
                 CREATE TABLE IF NOT EXISTS "{table}" (
                     "queue" TEXT NOT NULL,
                     "paused_on_utc" TEXT NOT NULL,
                     "pause_note" TEXT NULL,
                     CONSTRAINT "pk_{table}" PRIMARY KEY ("queue")
                 );
                 """
        };
    }
}

/// <summary>
/// Version 6 of the job stream (spec 0082): on <c>elarion_jobs</c> the latest progress a job reported
/// (<c>progress_percent</c>, <c>progress_text</c>, <c>progress_on_utc</c>) and the state it saved (<c>saved_state</c>).
/// </summary>
/// <remarks>
/// <para>
/// Four nullable columns without a default: PostgreSQL adds them to its catalog and rewrites no row, and SQLite changes
/// only the table's definition, so the step takes a moment on a table of any size. The progress is written at most once
/// in two seconds per running job, by the job's primary key, and the claim reads it with the row (three small values).
/// The state is read only when a run loads it or an operator reads one job, never by the claim or a list.
/// </para>
/// <para>
/// The state is <c>text</c>, as the stored command is, not <c>json</c> or <c>jsonb</c>: the store serializes it itself,
/// so a check on every save would find nothing; <c>jsonb</c> would parse each save of a loop and change its member order;
/// and nothing queries inside a cursor. The text keeps the JSON exactly as it was written, and an operator who wants to
/// look into it casts it (<c>saved_state::json</c>). The progress text is <c>text</c> too; its length is checked where it
/// is reported (<c>IJobContext.MaxProgressTextLength</c>), so a later limit needs no step.
/// </para>
/// <para>
/// Under a store per tenant the application's own store gets the same columns
/// (<see cref="Catalog.JobsCatalogProgressMigration"/>).
/// </para>
/// </remarks>
internal sealed class JobProgressMigration : ICodeMigration {
    /// <inheritdoc />
    public string Version => "6";

    /// <inheritdoc />
    public string Description => "Add the progress and the saved state of a job";

    /// <inheritdoc />
    public Task ExecuteAsync(MigrationStepContext context, CancellationToken cancellationToken) {
        ArgumentNullException.ThrowIfNull(context);
        return context.ExecuteSqlAsync(Sql(context, "elarion_jobs"), cancellationToken);
    }

    /// <summary>The columns on <paramref name="table"/> on the database of <paramref name="context"/>.</summary>
    internal static string Sql(MigrationStepContext context, string table) {
        return StoreDatabase.PostgreSqlOrSqlite(context.Connection, JobsMigrations.StoreName) switch {
            StoreProvider.PostgreSql =>
                $"""
                 ALTER TABLE {table} ADD COLUMN IF NOT EXISTS progress_percent integer;
                 ALTER TABLE {table} ADD COLUMN IF NOT EXISTS progress_text text;
                 ALTER TABLE {table} ADD COLUMN IF NOT EXISTS progress_on_utc timestamp with time zone;
                 ALTER TABLE {table} ADD COLUMN IF NOT EXISTS saved_state text;
                 """,
            // SQLite has no IF NOT EXISTS here; the history runs the step once.
            _ =>
                $"""
                 ALTER TABLE "{table}" ADD COLUMN "progress_percent" INTEGER NULL;
                 ALTER TABLE "{table}" ADD COLUMN "progress_text" TEXT NULL;
                 ALTER TABLE "{table}" ADD COLUMN "progress_on_utc" TEXT NULL;
                 ALTER TABLE "{table}" ADD COLUMN "saved_state" TEXT NULL;
                 """
        };
    }
}

/// <summary>
/// Version 7 of the job stream (spec 0083, FR-012): a job that another job waits for. On <c>elarion_jobs</c> the job that
/// waits (<c>parent_id</c>, the job of a workflow run whose step the job runs) and the answer the job keeps for it
/// (<c>answer</c>), and a trigger that makes the waiting job due when the job it waits for ends.
/// </summary>
/// <remarks>
/// <para>
/// <b>The wake-up is part of the end.</b> <c>tr_elarion_jobs_wake_parent</c> fires when a job with a parent leaves
/// <c>waiting</c> or <c>running</c> for an ended state, in the statement that ends it, whichever path ends it: the worker's
/// end, the completion in the handler's transaction, a cancel, the move of a lost run. It sets the parent's due time to
/// the job's end, when the parent waits and is due later. The end and the wake-up commit or roll back together, so no
/// crash falls between them, and a node that reads the parent later finds it due without any signal of the node that
/// ended the job. A wake-up that finds the parent running or ended changes nothing: the worker that lets a parent wait
/// locks the job it waits for first and makes the parent due at once when that job already ended (<c>JobWorker</c>).
/// </para>
/// <para>
/// The trigger fires only for a job with a parent (its <c>WHEN</c> condition), so the end of every other job costs no
/// call. On PostgreSQL its function names the table it fired on, so it works in any schema; on SQLite it is a statement
/// of the trigger.
/// </para>
/// <para>
/// The two columns are nullable without a default, as those of version 6. The answer is <c>text</c>, as the command is;
/// only the parent's next advance reads it, never the claim or a list. The application's own store gets the columns
/// too (<see cref="Catalog.JobsCatalogParentMigration"/>), since every statement of the store reads the same columns; it
/// keeps no workflow run, so it gets no trigger.
/// </para>
/// </remarks>
internal sealed class JobParentMigration : ICodeMigration {
    /// <inheritdoc />
    public string Version => "7";

    /// <inheritdoc />
    public string Description => "Add the job a job is waited for by, its answer, and the wake-up of the waiting job";

    /// <inheritdoc />
    public Task ExecuteAsync(MigrationStepContext context, CancellationToken cancellationToken) {
        ArgumentNullException.ThrowIfNull(context);
        var columns = Columns(context, "elarion_jobs");
        var wakeUp = StoreDatabase.PostgreSqlOrSqlite(context.Connection, JobsMigrations.StoreName) switch {
            StoreProvider.PostgreSql =>
                """
                CREATE INDEX IF NOT EXISTS ix_elarion_jobs_parent ON elarion_jobs (parent_id) WHERE parent_id IS NOT NULL;
                CREATE OR REPLACE FUNCTION elarion_jobs_wake_parent() RETURNS trigger LANGUAGE plpgsql AS $wake$
                BEGIN
                    EXECUTE format(
                        'UPDATE %I.%I SET due_on_utc = $1 WHERE id = $2 AND state = ''waiting'' AND due_on_utc > $1',
                        TG_TABLE_SCHEMA, TG_TABLE_NAME)
                        USING NEW.ended_on_utc, NEW.parent_id;
                    RETURN NULL;
                END
                $wake$;
                DROP TRIGGER IF EXISTS tr_elarion_jobs_wake_parent ON elarion_jobs;
                CREATE TRIGGER tr_elarion_jobs_wake_parent AFTER UPDATE OF state ON elarion_jobs FOR EACH ROW
                    WHEN (NEW.parent_id IS NOT NULL AND NEW.state NOT IN ('waiting', 'running')
                          AND OLD.state IN ('waiting', 'running'))
                    EXECUTE FUNCTION elarion_jobs_wake_parent();
                """,
            _ =>
                """
                CREATE INDEX IF NOT EXISTS ix_elarion_jobs_parent ON elarion_jobs (parent_id) WHERE parent_id IS NOT NULL;
                CREATE TRIGGER IF NOT EXISTS tr_elarion_jobs_wake_parent AFTER UPDATE OF state ON elarion_jobs
                WHEN NEW.parent_id IS NOT NULL AND NEW.state NOT IN ('waiting', 'running')
                     AND OLD.state IN ('waiting', 'running')
                BEGIN
                    UPDATE elarion_jobs SET due_on_utc = NEW.ended_on_utc
                    WHERE id = NEW.parent_id AND state = 'waiting' AND due_on_utc > NEW.ended_on_utc;
                END;
                """
        };
        return context.ExecuteSqlAsync(columns + wakeUp, cancellationToken);
    }

    /// <summary>The columns on <paramref name="table"/> on the database of <paramref name="context"/>.</summary>
    internal static string Columns(MigrationStepContext context, string table) {
        return StoreDatabase.PostgreSqlOrSqlite(context.Connection, JobsMigrations.StoreName) switch {
            StoreProvider.PostgreSql =>
                $"""
                 ALTER TABLE {table} ADD COLUMN IF NOT EXISTS parent_id uuid;
                 ALTER TABLE {table} ADD COLUMN IF NOT EXISTS answer text;

                 """,
            // SQLite has no IF NOT EXISTS here; the history runs the step once.
            _ =>
                $"""
                 ALTER TABLE "{table}" ADD COLUMN "parent_id" TEXT NULL;
                 ALTER TABLE "{table}" ADD COLUMN "answer" TEXT NULL;

                 """
        };
    }
}

/// <summary>
/// Version 8 of the job stream (spec 0092): on <c>elarion_jobs</c> how often and for how long a job was postponed because
/// its handler answered <c>JobError.RetryAfter</c>, and <c>elarion_job_queue_holds</c>, a row per queue such an answer
/// holds, with the end of the hold and its reason.
/// </summary>
/// <remarks>
/// <para>
/// The columns have constant defaults: PostgreSQL adds them to its catalog and rewrites no row, and SQLite changes only
/// the table's definition. A node of an earlier build that inserts a job names none of them and gets the defaults.
/// <c>postponed</c> says that the waiting job waits because of its last postponement; the claim clears it. The sum is in
/// milliseconds, which both databases keep alike; the limit is no column, because it is code.
/// </para>
/// <para>
/// A hold ends by itself: the claim leaves a queue alone while <c>held_until</c> is later than its clock (<c>NOT EXISTS</c>
/// on the primary key, beside that of the pauses and inside the same statement), so no write ends it, and the purge
/// deletes the rows whose time passed. It is a table of its own and no column of the pauses, because the two begin and
/// end independently: a queue may be paused by an operator and held by a job at once.
/// </para>
/// <para>
/// Under a store per tenant the application's own store gets the same (<see cref="Catalog.JobsCatalogPostponementMigration"/>).
/// </para>
/// </remarks>
internal sealed class JobPostponementMigration : ICodeMigration {
    /// <inheritdoc />
    public string Version => "8";

    /// <inheritdoc />
    public string Description => "Add the postponement of a job and the holds of queues";

    /// <inheritdoc />
    public Task ExecuteAsync(MigrationStepContext context, CancellationToken cancellationToken) {
        ArgumentNullException.ThrowIfNull(context);
        return context.ExecuteSqlAsync(Sql(context, "elarion_jobs", "elarion_job_queue_holds"), cancellationToken);
    }

    /// <summary>
    /// The columns on <paramref name="jobs"/> and the table <paramref name="holds"/> on the database of
    /// <paramref name="context"/>.
    /// </summary>
    internal static string Sql(MigrationStepContext context, string jobs, string holds) {
        return StoreDatabase.PostgreSqlOrSqlite(context.Connection, JobsMigrations.StoreName) switch {
            StoreProvider.PostgreSql =>
                $"""
                 ALTER TABLE {jobs} ADD COLUMN IF NOT EXISTS postponed boolean NOT NULL DEFAULT false;
                 ALTER TABLE {jobs} ADD COLUMN IF NOT EXISTS postponed_count integer NOT NULL DEFAULT 0;
                 ALTER TABLE {jobs} ADD COLUMN IF NOT EXISTS postponed_ms bigint NOT NULL DEFAULT 0;
                 ALTER TABLE {jobs} ADD COLUMN IF NOT EXISTS postponed_reason text;
                 CREATE TABLE IF NOT EXISTS {holds} (
                     queue character varying(128) NOT NULL,
                     held_until timestamp with time zone NOT NULL,
                     reason text,
                     CONSTRAINT pk_{holds} PRIMARY KEY (queue)
                 );
                 """,
            // SQLite has no IF NOT EXISTS for a column; the history runs the step once.
            _ =>
                $"""
                 ALTER TABLE "{jobs}" ADD COLUMN "postponed" INTEGER NOT NULL DEFAULT 0;
                 ALTER TABLE "{jobs}" ADD COLUMN "postponed_count" INTEGER NOT NULL DEFAULT 0;
                 ALTER TABLE "{jobs}" ADD COLUMN "postponed_ms" INTEGER NOT NULL DEFAULT 0;
                 ALTER TABLE "{jobs}" ADD COLUMN "postponed_reason" TEXT NULL;
                 CREATE TABLE IF NOT EXISTS "{holds}" (
                     "queue" TEXT NOT NULL,
                     "held_until" TEXT NOT NULL,
                     "reason" TEXT NULL,
                     CONSTRAINT "pk_{holds}" PRIMARY KEY ("queue")
                 );
                 """
        };
    }
}

/// <summary>
/// Version 9 of the job stream (spec 0104): on <c>elarion_jobs</c> the role whose holder alone runs the job
/// (<c>role</c>).
/// </summary>
/// <remarks>
/// Nullable without a default, so no row is rewritten and a node of an earlier build inserts jobs without one. Such a node
/// does not look at the column and would run a job of any role, so jobs with a role come once every node is upgraded.
/// </remarks>
internal sealed class JobRoleMigration : ICodeMigration {
    /// <inheritdoc />
    public string Version => "9";

    /// <inheritdoc />
    public string Description => "Add the role of a job";

    /// <inheritdoc />
    public Task ExecuteAsync(MigrationStepContext context, CancellationToken cancellationToken) {
        ArgumentNullException.ThrowIfNull(context);
        return context.ExecuteSqlAsync(Sql(context, "elarion_jobs"), cancellationToken);
    }

    /// <summary>The column on <paramref name="jobs"/> on the database of <paramref name="context"/>.</summary>
    internal static string Sql(MigrationStepContext context, string jobs) {
        return StoreDatabase.PostgreSqlOrSqlite(context.Connection, JobsMigrations.StoreName) switch {
            StoreProvider.PostgreSql => $"ALTER TABLE {jobs} ADD COLUMN IF NOT EXISTS role character varying(200);",
            // SQLite has no IF NOT EXISTS for a column; the history runs the step once.
            _ => $"""ALTER TABLE "{jobs}" ADD COLUMN "role" TEXT NULL;"""
        };
    }
}

/// <summary>
/// Version 10 of the job stream (spec 0104): the order of a key. On <c>elarion_jobs</c> the job's place among the jobs of
/// its key (<c>order_no</c>), whether a final failure gives the place up (<c>order_continues</c>), and the due time of a job
/// that another one of its key blocks (<c>blocked_due_on_utc</c>), with the triggers that hand the places out and on.
/// </summary>
/// <remarks>
/// <para>
/// <b>The place.</b> <c>order_no</c> is null for a job whose key has no order. A statement that wants a place writes zero:
/// the insert of a new job, and the retry of one that gave its place up. The trigger <c>…_take_place</c> gives it the next
/// number, and blocks it when another job of the key holds a place: its due time moves to <c>blocked_due_on_utc</c>, and
/// <c>due_on_utc</c> becomes the store's "not due" (<see cref="JobStatements.NotDue"/>), so no claim, poll or count of
/// overdue jobs sees it, and none of them has a condition more. A job that gave its place up keeps the number negated.
/// </para>
/// <para>
/// <b>Handing it on.</b> <c>…_give_place</c> fires in the statement that ends a job, whichever path ends it: the worker's
/// end, the completion in the handler's transaction, a cancel, the move of a lost run. It takes the place away, and
/// <c>…_free_next</c>, after the statement, makes the first job of the key due if it is blocked. The end and the start of
/// the next one so commit or roll back together, and no crash falls between them.
/// </para>
/// <para>
/// <b>PostgreSQL.</b> Both take a transaction-scoped advisory lock of the key first, so two enqueues of one key commit in
/// the order of their numbers, and an enqueue and the end of the job before it see each other. The functions are volatile,
/// so each of their statements reads what committed while they waited for the lock. A transaction above read committed
/// keeps its old snapshot: its enqueue is always blocked, and its end may miss a job that came meanwhile. The worker frees
/// such a job (<see cref="JobOrder"/>). The next job's row is skipped when it is locked: a cancel that holds it waits for
/// the key's lock itself, and frees the one after it. The numbers come from a sequence, since such a snapshot
/// cannot tell the highest one.
/// </para>
/// <para>
/// <b>SQLite</b> has one writer, so no lock and no old snapshot; its triggers change the row after the statement, and the
/// number is one more than the highest place held in the key.
/// </para>
/// <para>
/// The columns are nullable or have a constant default, so no row is rewritten and a node of an earlier build inserts jobs
/// without a place. The index holds only the jobs with a place, so other jobs cost nothing in it.
/// </para>
/// </remarks>
internal sealed class JobOrderMigration : ICodeMigration {
    /// <inheritdoc />
    public string Version => "10";

    /// <inheritdoc />
    public string Description => "Add the order of the jobs of a key";

    /// <inheritdoc />
    public Task ExecuteAsync(MigrationStepContext context, CancellationToken cancellationToken) {
        ArgumentNullException.ThrowIfNull(context);
        return context.ExecuteSqlAsync(Sql(context, "elarion_jobs"), cancellationToken);
    }

    /// <summary>The columns, the index and the triggers on <paramref name="jobs"/> on the database of <paramref name="context"/>.</summary>
    internal static string Sql(MigrationStepContext context, string jobs) {
        return StoreDatabase.PostgreSqlOrSqlite(context.Connection, JobsMigrations.StoreName) switch {
            StoreProvider.PostgreSql => PostgreSql(jobs),
            _ => Sqlite(jobs)
        };
    }

    // The functions name the table they fire on, so they work in any schema.
    private static string PostgreSql(string jobs) {
        return $"""
                ALTER TABLE {jobs} ADD COLUMN IF NOT EXISTS order_no bigint;
                ALTER TABLE {jobs} ADD COLUMN IF NOT EXISTS order_continues boolean NOT NULL DEFAULT false;
                ALTER TABLE {jobs} ADD COLUMN IF NOT EXISTS blocked_due_on_utc timestamp with time zone;
                CREATE SEQUENCE IF NOT EXISTS {jobs}_order_seq;
                CREATE UNIQUE INDEX IF NOT EXISTS ux_{jobs}_order ON {jobs} (job_key, order_no) WHERE order_no > 0;

                CREATE OR REPLACE FUNCTION {jobs}_take_place() RETURNS trigger LANGUAGE plpgsql VOLATILE AS $take$
                DECLARE
                    blocked boolean;
                BEGIN
                    PERFORM pg_advisory_xact_lock(
                        hashtextextended(TG_TABLE_SCHEMA || '.' || TG_TABLE_NAME || '.order:' || NEW.job_key, 0));
                    NEW.order_no := nextval(format('%I.%I', TG_TABLE_SCHEMA, TG_TABLE_NAME || '_order_seq')::regclass);
                    blocked := current_setting('transaction_isolation') NOT IN ('read committed', 'read uncommitted');
                    IF NOT blocked THEN
                        EXECUTE format('SELECT EXISTS (SELECT 1 FROM %I.%I WHERE job_key = $1 AND order_no > 0)',
                            TG_TABLE_SCHEMA, TG_TABLE_NAME)
                            INTO blocked USING NEW.job_key;
                    END IF;
                    IF blocked THEN
                        NEW.blocked_due_on_utc := NEW.due_on_utc;
                        NEW.due_on_utc := '{NotDue}';
                    END IF;
                    RETURN NEW;
                END
                $take$;

                CREATE OR REPLACE FUNCTION {jobs}_give_place() RETURNS trigger LANGUAGE plpgsql VOLATILE AS $give$
                BEGIN
                    PERFORM pg_advisory_xact_lock(
                        hashtextextended(TG_TABLE_SCHEMA || '.' || TG_TABLE_NAME || '.order:' || NEW.job_key, 0));
                    NEW.order_no := -OLD.order_no;
                    NEW.due_on_utc := coalesce(NEW.blocked_due_on_utc, NEW.due_on_utc);
                    NEW.blocked_due_on_utc := NULL;
                    RETURN NEW;
                END
                $give$;

                CREATE OR REPLACE FUNCTION {jobs}_free_next() RETURNS trigger LANGUAGE plpgsql VOLATILE AS $free$
                BEGIN
                    EXECUTE format(
                        'UPDATE %1$I.%2$I SET due_on_utc = blocked_due_on_utc, blocked_due_on_utc = NULL '
                        'WHERE blocked_due_on_utc IS NOT NULL AND id = ('
                        '    SELECT id FROM %1$I.%2$I WHERE id = ('
                        '        SELECT id FROM %1$I.%2$I WHERE job_key = $1 AND order_no > 0 ORDER BY order_no LIMIT 1)'
                        '    FOR NO KEY UPDATE SKIP LOCKED)',
                        TG_TABLE_SCHEMA, TG_TABLE_NAME)
                        USING NEW.job_key;
                    RETURN NULL;
                END
                $free$;

                DROP TRIGGER IF EXISTS tr_{jobs}_take_place_insert ON {jobs};
                CREATE TRIGGER tr_{jobs}_take_place_insert BEFORE INSERT ON {jobs} FOR EACH ROW
                    WHEN (NEW.order_no = 0) EXECUTE FUNCTION {jobs}_take_place();
                DROP TRIGGER IF EXISTS tr_{jobs}_take_place ON {jobs};
                CREATE TRIGGER tr_{jobs}_take_place BEFORE UPDATE OF order_no ON {jobs} FOR EACH ROW
                    WHEN (NEW.order_no = 0) EXECUTE FUNCTION {jobs}_take_place();
                DROP TRIGGER IF EXISTS tr_{jobs}_give_place ON {jobs};
                CREATE TRIGGER tr_{jobs}_give_place BEFORE UPDATE OF state ON {jobs} FOR EACH ROW
                    WHEN ({GivesUp}) EXECUTE FUNCTION {jobs}_give_place();
                DROP TRIGGER IF EXISTS tr_{jobs}_free_next ON {jobs};
                CREATE TRIGGER tr_{jobs}_free_next AFTER UPDATE OF state ON {jobs} FOR EACH ROW
                    WHEN (OLD.order_no > 0 AND NEW.order_no < 0) EXECUTE FUNCTION {jobs}_free_next();
                """;
    }

    private static string Sqlite(string jobs) {
        // The place and the blocking of the row that asked for a place: the same after an insert and after a retry.
        var take = $"""
                    UPDATE "{jobs}" SET
                        "blocked_due_on_utc" = CASE WHEN {Held(jobs)} THEN "due_on_utc" END,
                        "due_on_utc" = CASE WHEN {Held(jobs)} THEN '{NotDue}:00' ELSE "due_on_utc" END,
                        "order_no" = (SELECT coalesce(max(p."order_no"), 0) + 1 FROM "{jobs}" p
                                      WHERE p."job_key" = NEW."job_key" AND p."order_no" > 0)
                    WHERE "id" = NEW."id";
                    """;
        // SQLite has no IF NOT EXISTS for a column; the history runs the step once.
        return $"""
                ALTER TABLE "{jobs}" ADD COLUMN "order_no" INTEGER NULL;
                ALTER TABLE "{jobs}" ADD COLUMN "order_continues" INTEGER NOT NULL DEFAULT 0;
                ALTER TABLE "{jobs}" ADD COLUMN "blocked_due_on_utc" TEXT NULL;
                CREATE UNIQUE INDEX IF NOT EXISTS "ux_{jobs}_order" ON "{jobs}" ("job_key", "order_no") WHERE "order_no" > 0;
                CREATE TRIGGER IF NOT EXISTS "tr_{jobs}_take_place_insert" AFTER INSERT ON "{jobs}"
                WHEN NEW."order_no" = 0
                BEGIN
                    {take}
                END;
                CREATE TRIGGER IF NOT EXISTS "tr_{jobs}_take_place" AFTER UPDATE OF "order_no" ON "{jobs}"
                WHEN NEW."order_no" = 0
                BEGIN
                    {take}
                END;
                CREATE TRIGGER IF NOT EXISTS "tr_{jobs}_give_place" AFTER UPDATE OF "state" ON "{jobs}"
                WHEN {GivesUp}
                BEGIN
                    UPDATE "{jobs}" SET "order_no" = -OLD."order_no",
                        "due_on_utc" = coalesce("blocked_due_on_utc", "due_on_utc"), "blocked_due_on_utc" = NULL
                    WHERE "id" = NEW."id";
                    UPDATE "{jobs}" SET "due_on_utc" = "blocked_due_on_utc", "blocked_due_on_utc" = NULL
                    WHERE "blocked_due_on_utc" IS NOT NULL AND "id" = (
                        SELECT p."id" FROM "{jobs}" p WHERE p."job_key" = NEW."job_key" AND p."order_no" > 0
                        ORDER BY p."order_no" LIMIT 1);
                END;
                """;

        static string Held(string jobs) {
            return $"""EXISTS (SELECT 1 FROM "{jobs}" p WHERE p."job_key" = NEW."job_key" AND p."order_no" > 0)""";
        }
    }

    // When a job with a place gives it up, for both databases: its end, but a final failure only where the key goes on.
    private const string GivesUp =
        "OLD.order_no > 0 AND (NEW.state IN ('succeeded', 'cancelled', 'superseded') "
        + "OR (NEW.state IN ('failed', 'interrupted') AND NEW.order_continues))";

    // JobStatements.NotDue as PostgreSQL reads it; with the minutes of the offset as the driver writes it on SQLite.
    private const string NotDue = "9999-01-01 00:00:00+00";
}
