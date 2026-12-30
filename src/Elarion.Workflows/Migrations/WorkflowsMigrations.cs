using Elarion.Migrations;
using Elarion.Sql.Stores;
using Elarion.TenantColumns;

namespace Elarion.Workflows.Migrations;

/// <summary>
/// The migration stream of the workflow store (spec 0083, FR-002), with a history table of its own. It names no table of
/// the queue or the job store, whose rows a run finds by its id. A host without the package has none of its tables.
/// </summary>
internal static class WorkflowsMigrations {
    /// <summary>The store's name in the refusal of a database it does not support.</summary>
    public const string StoreName = "The Elarion workflow store";

    /// <summary>The stream, registered once by <c>AddElarionWorkflows</c>.</summary>
    public static readonly MigrationStream Stream = new() {
        Name = "Elarion.Workflows",
        HistoryTableName = "elarion_workflows_schema_history",
        Scopes = [new MigrationStreamScope(typeof(WorkflowsMigrations).Assembly, typeof(WorkflowsMigrations).Namespace)]
    };
}

/// <summary>
/// Version 1 of the workflow stream (spec 0083): <c>elarion_workflow_runs</c>, one row per run;
/// <c>elarion_workflow_steps</c>, one row per recorded step; and <c>elarion_workflow_signals</c>, the signals a run keeps
/// until a wait answers them.
/// </summary>
/// <remarks>
/// <para>
/// <b>Runs.</b> The row is the run: its input, its state, its error, and <c>advances</c>, the number every write of an
/// advance checks (<see cref="WorkflowRunStore"/>). <c>latest</c> marks the newest run of a workflow, tenant and key. The
/// unique index <c>ux_elarion_workflow_runs_latest</c> holds one such row per key, so two starts of one key on two nodes
/// meet on it: the second waits for the first's commit and then finds its run (FR-006). A start that finds the latest run
/// ended takes the mark from it and adds the new run in one transaction. <c>ix_elarion_workflow_runs_ended</c> serves the
/// purge.
/// </para>
/// <para>
/// <b>Cancel and undo (FR-024 to FR-028).</b> <c>cancel_mode</c> is null until someone cancels the run, then <c>end</c> (end
/// without undo) or <c>undo</c> (run the undos, then end as cancelled). <c>undoing</c> is set once the run began to run its
/// undos; <c>undo_incomplete</c> says that an undo failed for good, or that the run was cancelled without undo while it ran
/// its undos.
/// </para>
/// <para>
/// <b>Stall (FR-030 to FR-032, FR-044).</b> <c>stalled_on_utc</c> is null until an advance finds that the method no longer
/// fits the run's record, then the time the run first stalled for <c>stall_reason</c>. <c>stall_build</c> is the build whose
/// advance stalled it last, which the sweep leaves alone, and <c>stall_position</c> the place, from 1, of the first record
/// that no longer fits, which accepting the change deletes from. The partial index holds the stalled runs only.
/// </para>
/// <para>
/// <b>Steps.</b> A step is found by its name (FR-014): the primary key is the run and the position, the order the steps ran
/// in, and <c>ux_elarion_workflow_steps_name</c> refuses a second record of one name. The answer is the JSON of the
/// handler's success value, at most 1 MB (FR-015); a failed step has an error instead. A wait for a signal
/// (<c>@signal:{name}#{n}</c>), a delay (<c>@delay#{n}</c>) and an undo (<c>@undo:{step}</c>, so a name has up to 134
/// characters) are records too. <c>until_on_utc</c> is the deadline of a wait or a delay, recorded the first time the
/// method reaches it, so a replay waits for the same instant; it is null for a step.
/// </para>
/// <para>
/// <b>Signals.</b> A wait deletes the oldest row of its name in the transaction that records the value. <c>id</c> is the order
/// the signals were sent in (FR-019), an identity on PostgreSQL and the row id on SQLite, which gives a new row an id above
/// every row that is kept.
/// </para>
/// <para>
/// Steps and signals go with their run: a cascade on PostgreSQL. SQLite enforces a reference only on a connection with
/// foreign keys on, so triggers do it there in any case.
/// </para>
/// </remarks>
internal sealed class WorkflowTablesMigration : ICodeMigration {
    /// <inheritdoc />
    public string Version => "1";

    /// <inheritdoc />
    public string Description => "Create the tables of workflow runs, steps and signals";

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
                    input text NOT NULL,
                    state character varying(16) NOT NULL,
                    advances integer NOT NULL DEFAULT 0,
                    error text,
                    ended_on_utc timestamp with time zone,
                    trace_parent character varying(128),
                    cancel_mode character varying(8),
                    undoing boolean NOT NULL DEFAULT false,
                    undo_incomplete boolean NOT NULL DEFAULT false,
                    stalled_on_utc timestamp with time zone,
                    stall_reason text,
                    stall_build character varying(64),
                    stall_position integer,
                    CONSTRAINT pk_elarion_workflow_runs PRIMARY KEY (id)
                );
                CREATE UNIQUE INDEX IF NOT EXISTS ux_elarion_workflow_runs_latest
                    ON elarion_workflow_runs (tenant_id, workflow, run_key) WHERE latest;
                CREATE INDEX IF NOT EXISTS ix_elarion_workflow_runs_ended
                    ON elarion_workflow_runs (ended_on_utc) WHERE ended_on_utc IS NOT NULL;
                CREATE INDEX IF NOT EXISTS ix_elarion_workflow_runs_stalled
                    ON elarion_workflow_runs (stall_build) WHERE stalled_on_utc IS NOT NULL;
                CREATE TABLE IF NOT EXISTS elarion_workflow_steps (
                    run_id uuid NOT NULL,
                    position integer NOT NULL,
                    name character varying(134) NOT NULL,
                    step_id uuid NOT NULL,
                    state character varying(16) NOT NULL,
                    answer text,
                    error text,
                    ended_on_utc timestamp with time zone NOT NULL,
                    until_on_utc timestamp with time zone,
                    CONSTRAINT pk_elarion_workflow_steps PRIMARY KEY (run_id, position),
                    CONSTRAINT fk_elarion_workflow_steps_run FOREIGN KEY (run_id) REFERENCES elarion_workflow_runs (id)
                        ON DELETE CASCADE
                );
                CREATE UNIQUE INDEX IF NOT EXISTS ux_elarion_workflow_steps_name
                    ON elarion_workflow_steps (run_id, name);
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
                CREATE TABLE IF NOT EXISTS "elarion_workflow_runs" (
                    "id" TEXT NOT NULL,
                    "tenant_id" TEXT NOT NULL DEFAULT '',
                    "workflow" TEXT NOT NULL,
                    "run_key" TEXT NOT NULL,
                    "latest" INTEGER NOT NULL,
                    "started_on_utc" TEXT NOT NULL,
                    "input" TEXT NOT NULL,
                    "state" TEXT NOT NULL,
                    "advances" INTEGER NOT NULL DEFAULT 0,
                    "error" TEXT NULL,
                    "ended_on_utc" TEXT NULL,
                    "trace_parent" TEXT NULL,
                    "cancel_mode" TEXT NULL,
                    "undoing" INTEGER NOT NULL DEFAULT 0,
                    "undo_incomplete" INTEGER NOT NULL DEFAULT 0,
                    "stalled_on_utc" TEXT NULL,
                    "stall_reason" TEXT NULL,
                    "stall_build" TEXT NULL,
                    "stall_position" INTEGER NULL,
                    CONSTRAINT "pk_elarion_workflow_runs" PRIMARY KEY ("id")
                );
                CREATE UNIQUE INDEX IF NOT EXISTS ux_elarion_workflow_runs_latest
                    ON elarion_workflow_runs (tenant_id, workflow, run_key) WHERE latest;
                CREATE INDEX IF NOT EXISTS ix_elarion_workflow_runs_ended
                    ON elarion_workflow_runs (ended_on_utc) WHERE ended_on_utc IS NOT NULL;
                CREATE INDEX IF NOT EXISTS ix_elarion_workflow_runs_stalled
                    ON elarion_workflow_runs (stall_build) WHERE stalled_on_utc IS NOT NULL;
                CREATE TABLE IF NOT EXISTS "elarion_workflow_steps" (
                    "run_id" TEXT NOT NULL,
                    "position" INTEGER NOT NULL,
                    "name" TEXT NOT NULL,
                    "step_id" TEXT NOT NULL,
                    "state" TEXT NOT NULL,
                    "answer" TEXT NULL,
                    "error" TEXT NULL,
                    "ended_on_utc" TEXT NOT NULL,
                    "until_on_utc" TEXT NULL,
                    CONSTRAINT "pk_elarion_workflow_steps" PRIMARY KEY ("run_id", "position"),
                    CONSTRAINT "fk_elarion_workflow_steps_run" FOREIGN KEY ("run_id") REFERENCES "elarion_workflow_runs" ("id")
                        ON DELETE CASCADE
                );
                CREATE UNIQUE INDEX IF NOT EXISTS ux_elarion_workflow_steps_name
                    ON elarion_workflow_steps (run_id, name);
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
                CREATE TRIGGER IF NOT EXISTS tr_elarion_workflow_runs_delete_steps AFTER DELETE ON elarion_workflow_runs
                BEGIN
                    DELETE FROM elarion_workflow_steps WHERE run_id = old.id;
                END;
                CREATE TRIGGER IF NOT EXISTS tr_elarion_workflow_runs_delete_signals AFTER DELETE ON elarion_workflow_runs
                BEGIN
                    DELETE FROM elarion_workflow_signals WHERE run_id = old.id;
                END;
                """
        };
        return context.ExecuteSqlAsync(sql, cancellationToken);
    }
}

/// <summary>Version 2 of the workflow stream: a run is in the store of its tenant, so its row names none (ADR-0327).</summary>
internal sealed class WorkflowsWithoutTenantMigration : ICodeMigration {
    /// <inheritdoc />
    public string Version => "2";

    /// <inheritdoc />
    public string Description => "Drop the tenant of a run";

    /// <inheritdoc />
    public async Task ExecuteAsync(MigrationStepContext context, CancellationToken cancellationToken) {
        ArgumentNullException.ThrowIfNull(context);
        await TenantColumn.ThrowIfSharedAsync(context, "elarion_workflow_runs", cancellationToken).ConfigureAwait(false);
        // The index first: SQLite drops no column that an index has.
        await context.ExecuteSqlAsync(
            """
            DROP INDEX ux_elarion_workflow_runs_latest;
            ALTER TABLE elarion_workflow_runs DROP COLUMN tenant_id;
            CREATE UNIQUE INDEX ux_elarion_workflow_runs_latest ON elarion_workflow_runs (workflow, run_key) WHERE latest;
            """, cancellationToken).ConfigureAwait(false);
    }
}
