using Elarion.Migrations;
using Elarion.Sql.Stores;

namespace Elarion.Workflows.Migrations;

/// <summary>
/// The migration stream of the workflow store (spec 0083, FR-002): its own history table, after the job store's stream,
/// whose <c>elarion_jobs</c> its runs reference. A host without the package has none of its tables.
/// </summary>
internal static class WorkflowsMigrations {
    /// <summary>The store's name in the refusal of a database it does not support.</summary>
    public const string StoreName = "The Elarion workflow store";

    /// <summary>The stream, registered once by <c>AddElarionWorkflows</c>.</summary>
    public static readonly MigrationStream Stream = new() {
        Name = "Elarion.Workflows",
        HistoryTableName = "elarion_workflows_schema_history",
        DependsOn = ["Elarion.Jobs"],
        Scopes = [new MigrationStreamScope(typeof(WorkflowsMigrations).Assembly, typeof(WorkflowsMigrations).Namespace)]
    };
}

/// <summary>
/// Version 1 of the workflow stream (spec 0083): <c>elarion_workflow_runs</c>, one row per run beside the run's job, and
/// <c>elarion_workflow_steps</c>, one row per recorded step.
/// </summary>
/// <remarks>
/// <para>
/// A run's id is the id of its job, which holds its input (the job's command), its state, its attempts, its tenant and its
/// last error. The run row adds what the job does not have: the workflow's name and key the start was made with, the time
/// it started, and <c>latest</c>, which marks the newest run of a workflow, tenant and key. The unique index
/// <c>ux_elarion_workflow_runs_latest</c> holds one such row per key, so two starts of one key on two nodes meet on it:
/// the second waits for the first's commit and then finds its run (FR-006). A start that finds the latest run ended
/// takes the mark from it and adds the new run in one transaction.
/// </para>
/// <para>
/// The run references its job with <c>ON DELETE CASCADE</c>, so the purge of ended jobs takes runs and steps along, and
/// the reference is checked at commit (<c>DEFERRABLE INITIALLY DEFERRED</c>), since a start writes the run before the
/// job. SQLite enforces it only on a connection with foreign keys on; triggers delete a deleted job's run and a deleted
/// run's steps there in any case.
/// </para>
/// <para>
/// A step is found by its name (FR-014): the primary key is the run and the position, the order the steps ran in, and
/// <c>ux_elarion_workflow_steps_name</c> refuses a second record of one name. The answer is the JSON of the handler's
/// success value, at most 1 MB (FR-015); a failed step has an error instead.
/// </para>
/// </remarks>
internal sealed class WorkflowTablesMigration : ICodeMigration {
    /// <inheritdoc />
    public string Version => "1";

    /// <inheritdoc />
    public string Description => "Create the workflow run and step tables";

    /// <inheritdoc />
    public Task ExecuteAsync(MigrationStepContext context, CancellationToken cancellationToken) {
        ArgumentNullException.ThrowIfNull(context);
        var sql = StoreDatabase.PostgreSqlOrSqlite(context.Connection, WorkflowsMigrations.StoreName) switch {
            StoreProvider.PostgreSql =>
                """
                CREATE TABLE IF NOT EXISTS elarion_workflow_runs (
                    id uuid NOT NULL,
                    tenant_id text NOT NULL DEFAULT '',
                    workflow character varying(128) NOT NULL,
                    run_key text NOT NULL,
                    latest boolean NOT NULL,
                    started_on_utc timestamp with time zone NOT NULL,
                    CONSTRAINT pk_elarion_workflow_runs PRIMARY KEY (id),
                    CONSTRAINT fk_elarion_workflow_runs_job FOREIGN KEY (id) REFERENCES elarion_jobs (id)
                        ON DELETE CASCADE DEFERRABLE INITIALLY DEFERRED
                );
                CREATE UNIQUE INDEX IF NOT EXISTS ux_elarion_workflow_runs_latest
                    ON elarion_workflow_runs (tenant_id, workflow, run_key) WHERE latest;
                CREATE TABLE IF NOT EXISTS elarion_workflow_steps (
                    run_id uuid NOT NULL,
                    position integer NOT NULL,
                    name character varying(128) NOT NULL,
                    step_id uuid NOT NULL,
                    state character varying(16) NOT NULL,
                    answer text,
                    error text,
                    ended_on_utc timestamp with time zone NOT NULL,
                    CONSTRAINT pk_elarion_workflow_steps PRIMARY KEY (run_id, position),
                    CONSTRAINT fk_elarion_workflow_steps_run FOREIGN KEY (run_id) REFERENCES elarion_workflow_runs (id)
                        ON DELETE CASCADE
                );
                CREATE UNIQUE INDEX IF NOT EXISTS ux_elarion_workflow_steps_name
                    ON elarion_workflow_steps (run_id, name);
                """,
            _ =>
                """
                CREATE TABLE IF NOT EXISTS "elarion_workflow_runs" (
                    "id" TEXT NOT NULL,
                    "tenant_id" TEXT NOT NULL DEFAULT '',
                    "workflow" TEXT NOT NULL,
                    "run_key" TEXT NOT NULL,
                    "latest" INTEGER NOT NULL,
                    "started_on_utc" TEXT NOT NULL,
                    CONSTRAINT "pk_elarion_workflow_runs" PRIMARY KEY ("id"),
                    CONSTRAINT "fk_elarion_workflow_runs_job" FOREIGN KEY ("id") REFERENCES "elarion_jobs" ("id")
                        ON DELETE CASCADE DEFERRABLE INITIALLY DEFERRED
                );
                CREATE UNIQUE INDEX IF NOT EXISTS ux_elarion_workflow_runs_latest
                    ON elarion_workflow_runs (tenant_id, workflow, run_key) WHERE latest;
                CREATE TABLE IF NOT EXISTS "elarion_workflow_steps" (
                    "run_id" TEXT NOT NULL,
                    "position" INTEGER NOT NULL,
                    "name" TEXT NOT NULL,
                    "step_id" TEXT NOT NULL,
                    "state" TEXT NOT NULL,
                    "answer" TEXT NULL,
                    "error" TEXT NULL,
                    "ended_on_utc" TEXT NOT NULL,
                    CONSTRAINT "pk_elarion_workflow_steps" PRIMARY KEY ("run_id", "position"),
                    CONSTRAINT "fk_elarion_workflow_steps_run" FOREIGN KEY ("run_id") REFERENCES "elarion_workflow_runs" ("id")
                        ON DELETE CASCADE
                );
                CREATE UNIQUE INDEX IF NOT EXISTS ux_elarion_workflow_steps_name
                    ON elarion_workflow_steps (run_id, name);
                CREATE TRIGGER IF NOT EXISTS tr_elarion_jobs_delete_workflow_run AFTER DELETE ON elarion_jobs
                BEGIN
                    DELETE FROM elarion_workflow_runs WHERE id = old.id;
                END;
                CREATE TRIGGER IF NOT EXISTS tr_elarion_workflow_runs_delete_steps AFTER DELETE ON elarion_workflow_runs
                BEGIN
                    DELETE FROM elarion_workflow_steps WHERE run_id = old.id;
                END;
                """
        };
        return context.ExecuteSqlAsync(sql, cancellationToken);
    }
}

/// <summary>
/// Version 2 of the workflow stream (spec 0083, FR-018 to FR-021): the deadline of a wait or a delay on its record
/// (<c>until_on_utc</c>), and <c>elarion_workflow_signals</c>, the signals a run keeps until a wait answers them.
/// </summary>
/// <remarks>
/// <para>
/// A wait for a signal and a delay are records of the run, as steps are, named <c>@signal:{name}#{n}</c> and
/// <c>@delay#{n}</c>. Their deadline is recorded the first time the method reaches them, so a replay waits for the same
/// instant; it is null for a step.
/// </para>
/// <para>
/// A signal row is kept until a wait takes it: the wait deletes the oldest row of its name in the transaction that records
/// the value, behind the hold of the run's job. <c>id</c> is the order the signals were sent in (FR-019), an identity on
/// PostgreSQL and the row id on SQLite, which gives a new row an id above every row that is kept; the index
/// <c>ix_elarion_workflow_signals_run</c> finds the oldest of a name. The rows go with their run (a cascade on
/// PostgreSQL, a trigger on SQLite), and so with the purge of its job.
/// </para>
/// </remarks>
internal sealed class WorkflowSignalsMigration : ICodeMigration {
    /// <inheritdoc />
    public string Version => "2";

    /// <inheritdoc />
    public string Description => "Add the deadline of waits and delays, and the signals a run keeps";

    /// <inheritdoc />
    public Task ExecuteAsync(MigrationStepContext context, CancellationToken cancellationToken) {
        ArgumentNullException.ThrowIfNull(context);
        var sql = StoreDatabase.PostgreSqlOrSqlite(context.Connection, WorkflowsMigrations.StoreName) switch {
            StoreProvider.PostgreSql =>
                """
                ALTER TABLE elarion_workflow_steps ADD COLUMN IF NOT EXISTS until_on_utc timestamp with time zone;
                CREATE TABLE IF NOT EXISTS elarion_workflow_signals (
                    id bigint GENERATED ALWAYS AS IDENTITY,
                    run_id uuid NOT NULL,
                    name character varying(100) NOT NULL,
                    value text NOT NULL,
                    sent_on_utc timestamp with time zone NOT NULL,
                    CONSTRAINT pk_elarion_workflow_signals PRIMARY KEY (id),
                    CONSTRAINT fk_elarion_workflow_signals_run FOREIGN KEY (run_id) REFERENCES elarion_workflow_runs (id)
                        ON DELETE CASCADE
                );
                CREATE INDEX IF NOT EXISTS ix_elarion_workflow_signals_run
                    ON elarion_workflow_signals (run_id, name, id);
                """,
            _ =>
                """
                ALTER TABLE "elarion_workflow_steps" ADD COLUMN "until_on_utc" TEXT NULL;
                CREATE TABLE IF NOT EXISTS "elarion_workflow_signals" (
                    "id" INTEGER NOT NULL CONSTRAINT "pk_elarion_workflow_signals" PRIMARY KEY,
                    "run_id" TEXT NOT NULL,
                    "name" TEXT NOT NULL,
                    "value" TEXT NOT NULL,
                    "sent_on_utc" TEXT NOT NULL,
                    CONSTRAINT "fk_elarion_workflow_signals_run" FOREIGN KEY ("run_id") REFERENCES "elarion_workflow_runs" ("id")
                        ON DELETE CASCADE
                );
                CREATE INDEX IF NOT EXISTS ix_elarion_workflow_signals_run
                    ON elarion_workflow_signals (run_id, name, id);
                CREATE TRIGGER IF NOT EXISTS tr_elarion_workflow_runs_delete_signals AFTER DELETE ON elarion_workflow_runs
                BEGIN
                    DELETE FROM elarion_workflow_signals WHERE run_id = old.id;
                END;
                """
        };
        return context.ExecuteSqlAsync(sql, cancellationToken);
    }
}
