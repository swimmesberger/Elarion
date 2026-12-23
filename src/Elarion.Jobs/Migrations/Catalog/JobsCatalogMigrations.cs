using Elarion.Migrations;
using Elarion.Sql.Stores;

namespace Elarion.Jobs.Migrations.Catalog;

/// <summary>
/// The migration stream of the application's own job store (spec 0070, FR-009): where the host keeps a store per tenant,
/// the jobs of the whole application are kept in the tenant catalog, with a history of their own,
/// <c>elarion_catalog_jobs_schema_history</c>. Its tables have names of their own, because the database commands that
/// build a throwaway database run the steps of every stream on one database.
/// </summary>
internal static class JobsCatalogMigrations {
    /// <summary>The stream, registered by <c>AddElarionJobs</c> on a host that keeps a store per tenant.</summary>
    public static readonly MigrationStream Stream = new() {
        Name = "Elarion.Jobs.Catalog",
        HistoryTableName = "elarion_catalog_jobs_schema_history",
        Scopes = [new MigrationStreamScope(typeof(JobsCatalogMigrations).Assembly, typeof(JobsCatalogMigrations).Namespace)],
        Store = MigrationStore.Catalog
    };
}

/// <summary>
/// Version 1 of the catalog's job stream: the four tables of the job store (<c>elarion_catalog_jobs</c>,
/// <c>elarion_catalog_job_workers</c>, <c>elarion_catalog_job_schedules</c>, <c>elarion_catalog_job_once</c>) with their
/// indexes, as versions 1 to 3 of the job stream leave them in every other store, each only when it is missing.
/// </summary>
/// <remarks>
/// The indexes and the reference of the once-keys hold the same rules as in a tenant's store and on one database
/// (<see cref="JobsTableMigration"/>, <see cref="JobSchedulesMigration"/>, <see cref="JobOnceMigration"/> say which).
/// </remarks>
internal sealed class JobsCatalogTablesMigration : ICodeMigration {
    /// <inheritdoc />
    public string Version => "1";

    /// <inheritdoc />
    public string Description => "Create the job tables of the application's own store";

    /// <inheritdoc />
    public Task ExecuteAsync(MigrationStepContext context, CancellationToken cancellationToken) {
        ArgumentNullException.ThrowIfNull(context);
        var sql = StoreDatabase.PostgreSqlOrSqlite(context.Connection, JobsMigrations.StoreName) switch {
            StoreProvider.PostgreSql =>
                """
                CREATE TABLE IF NOT EXISTS elarion_catalog_jobs (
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
                    planned_for timestamp with time zone,
                    schedule_name character varying(128),
                    CONSTRAINT pk_elarion_catalog_jobs PRIMARY KEY (id)
                );
                CREATE INDEX IF NOT EXISTS ix_elarion_catalog_jobs_due
                    ON elarion_catalog_jobs (queue, due_on_utc, id) WHERE state = 'waiting';
                CREATE UNIQUE INDEX IF NOT EXISTS ux_elarion_catalog_jobs_running_key
                    ON elarion_catalog_jobs (job_key) WHERE state = 'running' AND job_key IS NOT NULL;
                CREATE UNIQUE INDEX IF NOT EXISTS ux_elarion_catalog_jobs_single_waiting
                    ON elarion_catalog_jobs (coalesce(tenant_id, ''), name, coalesce(job_key, '')) WHERE state = 'waiting' AND single_waiting;
                CREATE INDEX IF NOT EXISTS ix_elarion_catalog_jobs_worker
                    ON elarion_catalog_jobs (worker_id) WHERE state = 'running';
                CREATE INDEX IF NOT EXISTS ix_elarion_catalog_jobs_ended
                    ON elarion_catalog_jobs (ended_on_utc) WHERE ended_on_utc IS NOT NULL;
                CREATE INDEX IF NOT EXISTS ix_elarion_catalog_jobs_schedule
                    ON elarion_catalog_jobs (schedule_name, ended_on_utc) WHERE schedule_name IS NOT NULL AND state = 'succeeded';
                CREATE TABLE IF NOT EXISTS elarion_catalog_job_workers (
                    id uuid NOT NULL,
                    node text NOT NULL,
                    started_on_utc timestamp with time zone NOT NULL,
                    lease_until timestamp with time zone NOT NULL,
                    suspected_on timestamp with time zone,
                    CONSTRAINT pk_elarion_catalog_job_workers PRIMARY KEY (id)
                );
                CREATE TABLE IF NOT EXISTS elarion_catalog_job_schedules (
                    name character varying(128) NOT NULL,
                    handled_until timestamp with time zone NOT NULL,
                    last_job_id uuid,
                    paused_on_utc timestamp with time zone,
                    pause_note text,
                    renamed_to character varying(128),
                    CONSTRAINT pk_elarion_catalog_job_schedules PRIMARY KEY (name)
                );
                CREATE TABLE IF NOT EXISTS elarion_catalog_job_once (
                    tenant_id text NOT NULL DEFAULT '',
                    name character varying(128) NOT NULL,
                    once_key text NOT NULL,
                    job_id uuid NOT NULL,
                    CONSTRAINT pk_elarion_catalog_job_once PRIMARY KEY (tenant_id, name, once_key),
                    CONSTRAINT fk_elarion_catalog_job_once_job FOREIGN KEY (job_id) REFERENCES elarion_catalog_jobs (id)
                        ON DELETE CASCADE DEFERRABLE INITIALLY DEFERRED
                );
                CREATE INDEX IF NOT EXISTS ix_elarion_catalog_job_once_job ON elarion_catalog_job_once (job_id);
                """,
            _ =>
                """
                CREATE TABLE IF NOT EXISTS "elarion_catalog_jobs" (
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
                    "planned_for" TEXT NULL,
                    "schedule_name" TEXT NULL,
                    CONSTRAINT "pk_elarion_catalog_jobs" PRIMARY KEY ("id")
                );
                CREATE INDEX IF NOT EXISTS ix_elarion_catalog_jobs_due
                    ON elarion_catalog_jobs (queue, due_on_utc, id) WHERE state = 'waiting';
                CREATE UNIQUE INDEX IF NOT EXISTS ux_elarion_catalog_jobs_running_key
                    ON elarion_catalog_jobs (job_key) WHERE state = 'running' AND job_key IS NOT NULL;
                CREATE UNIQUE INDEX IF NOT EXISTS ux_elarion_catalog_jobs_single_waiting
                    ON elarion_catalog_jobs (coalesce(tenant_id, ''), name, coalesce(job_key, '')) WHERE state = 'waiting' AND single_waiting;
                CREATE INDEX IF NOT EXISTS ix_elarion_catalog_jobs_worker
                    ON elarion_catalog_jobs (worker_id) WHERE state = 'running';
                CREATE INDEX IF NOT EXISTS ix_elarion_catalog_jobs_ended
                    ON elarion_catalog_jobs (ended_on_utc) WHERE ended_on_utc IS NOT NULL;
                CREATE INDEX IF NOT EXISTS ix_elarion_catalog_jobs_schedule
                    ON elarion_catalog_jobs (schedule_name, ended_on_utc) WHERE schedule_name IS NOT NULL AND state = 'succeeded';
                CREATE TABLE IF NOT EXISTS "elarion_catalog_job_workers" (
                    "id" TEXT NOT NULL,
                    "node" TEXT NOT NULL,
                    "started_on_utc" TEXT NOT NULL,
                    "lease_until" TEXT NOT NULL,
                    "suspected_on" TEXT NULL,
                    CONSTRAINT "pk_elarion_catalog_job_workers" PRIMARY KEY ("id")
                );
                CREATE TABLE IF NOT EXISTS "elarion_catalog_job_schedules" (
                    "name" TEXT NOT NULL,
                    "handled_until" TEXT NOT NULL,
                    "last_job_id" TEXT NULL,
                    "paused_on_utc" TEXT NULL,
                    "pause_note" TEXT NULL,
                    "renamed_to" TEXT NULL,
                    CONSTRAINT "pk_elarion_catalog_job_schedules" PRIMARY KEY ("name")
                );
                CREATE TABLE IF NOT EXISTS "elarion_catalog_job_once" (
                    "tenant_id" TEXT NOT NULL DEFAULT '',
                    "name" TEXT NOT NULL,
                    "once_key" TEXT NOT NULL,
                    "job_id" TEXT NOT NULL,
                    CONSTRAINT "pk_elarion_catalog_job_once" PRIMARY KEY ("tenant_id", "name", "once_key"),
                    CONSTRAINT "fk_elarion_catalog_job_once_job" FOREIGN KEY ("job_id") REFERENCES "elarion_catalog_jobs" ("id")
                        ON DELETE CASCADE DEFERRABLE INITIALLY DEFERRED
                );
                CREATE INDEX IF NOT EXISTS ix_elarion_catalog_job_once_job ON elarion_catalog_job_once (job_id);
                CREATE TRIGGER IF NOT EXISTS tr_elarion_catalog_jobs_delete_once AFTER DELETE ON elarion_catalog_jobs
                BEGIN
                    DELETE FROM elarion_catalog_job_once WHERE job_id = old.id;
                END;
                """
        };
        return context.ExecuteSqlAsync(sql, cancellationToken);
    }
}

/// <summary>
/// Version 2 of the catalog's job stream (spec 0082): <c>ix_elarion_catalog_jobs_state</c>, the jobs of the application's
/// own store by state and id, as version 4 of the job stream adds it in every other store
/// (<see cref="JobStateIndexMigration"/> says why).
/// </summary>
internal sealed class JobsCatalogStateIndexMigration : ICodeMigration {
    /// <inheritdoc />
    public string Version => "2";

    /// <inheritdoc />
    public string Description => "Index the jobs of the application's own store by state";

    /// <inheritdoc />
    public Task ExecuteAsync(MigrationStepContext context, CancellationToken cancellationToken) {
        ArgumentNullException.ThrowIfNull(context);
        _ = StoreDatabase.PostgreSqlOrSqlite(context.Connection, JobsMigrations.StoreName);
        return context.ExecuteSqlAsync(
            "CREATE INDEX IF NOT EXISTS ix_elarion_catalog_jobs_state ON elarion_catalog_jobs (state, id);",
            cancellationToken);
    }
}

/// <summary>
/// Version 3 of the catalog's job stream (spec 0082): <c>elarion_catalog_job_queue_pauses</c>, the paused queues of the
/// application's own store, as version 5 of the job stream adds them in every other store
/// (<see cref="JobQueuePausesMigration"/> says why).
/// </summary>
internal sealed class JobsCatalogQueuePausesMigration : ICodeMigration {
    /// <inheritdoc />
    public string Version => "3";

    /// <inheritdoc />
    public string Description => "Create the queue pause table of the application's own store";

    /// <inheritdoc />
    public Task ExecuteAsync(MigrationStepContext context, CancellationToken cancellationToken) {
        ArgumentNullException.ThrowIfNull(context);
        return context.ExecuteSqlAsync(JobQueuePausesMigration.Sql(context, "elarion_catalog_job_queue_pauses"),
            cancellationToken);
    }
}

/// <summary>
/// Version 4 of the catalog's job stream (spec 0082): the progress and the saved state of the jobs of the application's
/// own store, as version 6 of the job stream adds them in every other store (<see cref="JobProgressMigration"/> says why).
/// </summary>
internal sealed class JobsCatalogProgressMigration : ICodeMigration {
    /// <inheritdoc />
    public string Version => "4";

    /// <inheritdoc />
    public string Description => "Add the progress and the saved state of a job of the application's own store";

    /// <inheritdoc />
    public Task ExecuteAsync(MigrationStepContext context, CancellationToken cancellationToken) {
        ArgumentNullException.ThrowIfNull(context);
        return context.ExecuteSqlAsync(JobProgressMigration.Sql(context, "elarion_catalog_jobs"), cancellationToken);
    }
}

/// <summary>
/// Version 5 of the catalog's job stream (spec 0083): the columns of a job that another job waits for, on the jobs of the
/// application's own store, as version 7 of the job stream adds them in every other store
/// (<see cref="JobParentMigration"/>). The application's own store keeps no workflow run, so no trigger.
/// </summary>
internal sealed class JobsCatalogParentMigration : ICodeMigration {
    /// <inheritdoc />
    public string Version => "5";

    /// <inheritdoc />
    public string Description => "Add the job a job of the application's own store is waited for by, and its answer";

    /// <inheritdoc />
    public Task ExecuteAsync(MigrationStepContext context, CancellationToken cancellationToken) {
        ArgumentNullException.ThrowIfNull(context);
        return context.ExecuteSqlAsync(JobParentMigration.Columns(context, "elarion_catalog_jobs"), cancellationToken);
    }
}

/// <summary>
/// Version 6 of the catalog's job stream (spec 0092): the postponement of the jobs of the application's own store and the
/// holds of its queues, as version 8 of the job stream adds them in every other store
/// (<see cref="JobPostponementMigration"/> says why).
/// </summary>
internal sealed class JobsCatalogPostponementMigration : ICodeMigration {
    /// <inheritdoc />
    public string Version => "6";

    /// <inheritdoc />
    public string Description => "Add the postponement of a job and the holds of queues of the application's own store";

    /// <inheritdoc />
    public Task ExecuteAsync(MigrationStepContext context, CancellationToken cancellationToken) {
        ArgumentNullException.ThrowIfNull(context);
        return context.ExecuteSqlAsync(
            JobPostponementMigration.Sql(context, "elarion_catalog_jobs", "elarion_catalog_job_queue_holds"),
            cancellationToken);
    }
}

/// <summary>
/// Version 7 of the catalog's job stream (spec 0104): the role of a job of the application's own store, as version 9 of
/// the job stream adds it in every other store (<see cref="JobRoleMigration"/>).
/// </summary>
internal sealed class JobsCatalogRoleMigration : ICodeMigration {
    /// <inheritdoc />
    public string Version => "7";

    /// <inheritdoc />
    public string Description => "Add the role of a job of the application's own store";

    /// <inheritdoc />
    public Task ExecuteAsync(MigrationStepContext context, CancellationToken cancellationToken) {
        ArgumentNullException.ThrowIfNull(context);
        return context.ExecuteSqlAsync(JobRoleMigration.Sql(context, "elarion_catalog_jobs"), cancellationToken);
    }
}

/// <summary>
/// Version 8 of the catalog's job stream (spec 0104): the order of a key for the jobs of the application's own store, as
/// version 10 of the job stream adds it in every other store (<see cref="JobOrderMigration"/> says why).
/// </summary>
internal sealed class JobsCatalogOrderMigration : ICodeMigration {
    /// <inheritdoc />
    public string Version => "8";

    /// <inheritdoc />
    public string Description => "Add the order of the jobs of a key of the application's own store";

    /// <inheritdoc />
    public Task ExecuteAsync(MigrationStepContext context, CancellationToken cancellationToken) {
        ArgumentNullException.ThrowIfNull(context);
        return context.ExecuteSqlAsync(JobOrderMigration.Sql(context, "elarion_catalog_jobs"), cancellationToken);
    }
}
