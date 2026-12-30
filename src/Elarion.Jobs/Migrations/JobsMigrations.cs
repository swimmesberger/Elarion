using Elarion.Migrations;
using Elarion.TenantColumns;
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

    /// <summary>
    /// The tables of a job store: the records of the jobs, their schedules (spec 0069) and the keys that make an enqueue
    /// happen once (spec 0073).
    /// </summary>
    /// <remarks>
    /// A job's row is written twice, when it is enqueued and when it ends: waiting, leases and attempts are its message's.
    /// The index by state leaves out the jobs that succeeded, which is most of them, so the end of a job writes one index.
    /// </remarks>
    public static string Tables(MigrationStepContext context, string jobs, string schedules, string once) {
        return StoreDatabase.PostgreSqlOrSqlite(context.Connection, StoreName) == StoreProvider.PostgreSql
            ? PostgreSql(jobs, schedules, once)
            : Sqlite(jobs, schedules, once);
    }

    /// <summary>
    /// What a job keeps beside its parent's id since version 2 (spec 0165): the resource the parent is a record of, and the
    /// trace the job was enqueued in, as the sixteen bytes it is. The trace has no index, which every enqueue would write in
    /// a place of its own: who looks for one names a range of time.
    /// </summary>
    /// <remarks>
    /// The rows that are there keep a parent without a resource, which <see cref="JobRow.JobParentOf"/> reads. Writing it here
    /// would hold the lock of the <c>ALTER TABLE</c> for as long as every such row takes, while the nodes of the earlier build
    /// enqueue and end jobs, and would miss the rows they write afterwards.
    /// </remarks>
    public static string ParentAndTrace(MigrationStepContext context, string jobs) {
        var trace = StoreDatabase.PostgreSqlOrSqlite(context.Connection, StoreName) == StoreProvider.PostgreSql ? "uuid" : "TEXT";
        return $"""
                ALTER TABLE {jobs} ADD COLUMN trace_id {trace};
                ALTER TABLE {jobs} ADD COLUMN parent_resource {(trace == "uuid" ? "character varying(128)" : trace)};
                """;
    }

    private static string PostgreSql(string jobs, string schedules, string once) {
        return $"""
                CREATE TABLE IF NOT EXISTS {jobs} (
                    id uuid NOT NULL,
                    name character varying(128) NOT NULL,
                    job_key text,
                    queue character varying(128) NOT NULL,
                    role character varying(200),
                    command text NOT NULL,
                    state character varying(16) NOT NULL,
                    enqueued_on_utc timestamp with time zone NOT NULL,
                    enqueued_by text,
                    tenant_id text,
                    parent_id uuid,
                    planned_for timestamp with time zone,
                    schedule_name character varying(128),
                    progress_percent integer,
                    progress_text character varying(256),
                    progress_on_utc timestamp with time zone,
                    saved_state text,
                    attempts integer NOT NULL DEFAULT 0,
                    due_on_utc timestamp with time zone,
                    started_on_utc timestamp with time zone,
                    ended_on_utc timestamp with time zone,
                    error text,
                    postponed_count integer,
                    postponed_ms bigint,
                    postponed_reason text,
                    holds_key boolean NOT NULL DEFAULT false,
                    CONSTRAINT pk_{jobs} PRIMARY KEY (id)
                );
                {Indexes(jobs)}
                CREATE TABLE IF NOT EXISTS {schedules} (
                    name character varying(128) NOT NULL,
                    handled_until timestamp with time zone NOT NULL,
                    last_job_id uuid,
                    paused_on_utc timestamp with time zone,
                    pause_note text,
                    renamed_to character varying(128),
                    CONSTRAINT pk_{schedules} PRIMARY KEY (name)
                );
                CREATE TABLE IF NOT EXISTS {once} (
                    tenant_id text NOT NULL DEFAULT '',
                    name character varying(128) NOT NULL,
                    once_key text NOT NULL,
                    job_id uuid NOT NULL,
                    CONSTRAINT pk_{once} PRIMARY KEY (tenant_id, name, once_key),
                    CONSTRAINT fk_{once}_job FOREIGN KEY (job_id) REFERENCES {jobs} (id)
                        ON DELETE CASCADE DEFERRABLE INITIALLY DEFERRED
                );
                CREATE INDEX IF NOT EXISTS ix_{once}_job ON {once} (job_id);
                """;
    }

    /// <summary>What version 3 does: no job and no once-key names a tenant (ADR-0327).</summary>
    public static async Task WithoutTenantAsync(MigrationStepContext context, string jobs, string once, CancellationToken cancellationToken) {
        await TenantColumn.ThrowIfSharedAsync(context, jobs, cancellationToken).ConfigureAwait(false);
        await TenantColumn.ThrowIfSharedAsync(context, once, cancellationToken).ConfigureAwait(false);
        await context.ExecuteSqlAsync(
            StoreDatabase.PostgreSqlOrSqlite(context.Connection, StoreName) == StoreProvider.PostgreSql
                ? $"""
                   ALTER TABLE {jobs} DROP COLUMN tenant_id;
                   ALTER TABLE {once} DROP CONSTRAINT pk_{once}, DROP COLUMN tenant_id,
                       ADD CONSTRAINT pk_{once} PRIMARY KEY (name, once_key);
                   """
                // SQLite does not change a primary key.
                : $"""
                   ALTER TABLE {jobs} DROP COLUMN tenant_id;
                   CREATE TABLE {once}_new (
                       "name" TEXT NOT NULL,
                       "once_key" TEXT NOT NULL,
                       "job_id" TEXT NOT NULL,
                       CONSTRAINT "pk_{once}" PRIMARY KEY ("name", "once_key"),
                       CONSTRAINT "fk_{once}_job" FOREIGN KEY ("job_id") REFERENCES "{jobs}" ("id")
                           ON DELETE CASCADE DEFERRABLE INITIALLY DEFERRED
                   );
                   INSERT INTO {once}_new (name, once_key, job_id) SELECT name, once_key, job_id FROM {once};
                   DROP TRIGGER tr_{jobs}_delete_once;
                   DROP TABLE {once};
                   ALTER TABLE {once}_new RENAME TO {once};
                   CREATE INDEX ix_{once}_job ON {once} (job_id);
                   CREATE TRIGGER tr_{jobs}_delete_once AFTER DELETE ON {jobs}
                   BEGIN
                       DELETE FROM {once} WHERE job_id = old.id;
                   END;
                   """, cancellationToken).ConfigureAwait(false);
    }

    private static string Sqlite(string jobs, string schedules, string once) {
        return $"""
                CREATE TABLE IF NOT EXISTS "{jobs}" (
                    "id" TEXT NOT NULL,
                    "name" TEXT NOT NULL,
                    "job_key" TEXT NULL,
                    "queue" TEXT NOT NULL,
                    "role" TEXT NULL,
                    "command" TEXT NOT NULL,
                    "state" TEXT NOT NULL,
                    "enqueued_on_utc" TEXT NOT NULL,
                    "enqueued_by" TEXT NULL,
                    "tenant_id" TEXT NULL,
                    "parent_id" TEXT NULL,
                    "planned_for" TEXT NULL,
                    "schedule_name" TEXT NULL,
                    "progress_percent" INTEGER NULL,
                    "progress_text" TEXT NULL,
                    "progress_on_utc" TEXT NULL,
                    "saved_state" TEXT NULL,
                    "attempts" INTEGER NOT NULL DEFAULT 0,
                    "due_on_utc" TEXT NULL,
                    "started_on_utc" TEXT NULL,
                    "ended_on_utc" TEXT NULL,
                    "error" TEXT NULL,
                    "postponed_count" INTEGER NULL,
                    "postponed_ms" INTEGER NULL,
                    "postponed_reason" TEXT NULL,
                    "holds_key" INTEGER NOT NULL DEFAULT 0,
                    CONSTRAINT "pk_{jobs}" PRIMARY KEY ("id")
                );
                {Indexes(jobs)}
                CREATE TABLE IF NOT EXISTS "{schedules}" (
                    "name" TEXT NOT NULL,
                    "handled_until" TEXT NOT NULL,
                    "last_job_id" TEXT NULL,
                    "paused_on_utc" TEXT NULL,
                    "pause_note" TEXT NULL,
                    "renamed_to" TEXT NULL,
                    CONSTRAINT "pk_{schedules}" PRIMARY KEY ("name")
                );
                CREATE TABLE IF NOT EXISTS "{once}" (
                    "tenant_id" TEXT NOT NULL DEFAULT '',
                    "name" TEXT NOT NULL,
                    "once_key" TEXT NOT NULL,
                    "job_id" TEXT NOT NULL,
                    CONSTRAINT "pk_{once}" PRIMARY KEY ("tenant_id", "name", "once_key"),
                    CONSTRAINT "fk_{once}_job" FOREIGN KEY ("job_id") REFERENCES "{jobs}" ("id")
                        ON DELETE CASCADE DEFERRABLE INITIALLY DEFERRED
                );
                CREATE INDEX IF NOT EXISTS ix_{once}_job ON {once} (job_id);
                CREATE TRIGGER IF NOT EXISTS tr_{jobs}_delete_once AFTER DELETE ON {jobs}
                BEGIN
                    DELETE FROM {once} WHERE job_id = old.id;
                END;
                """;
    }

    private static string Indexes(string jobs) {
        return $"""
                CREATE INDEX IF NOT EXISTS ix_{jobs}_state ON {jobs} (state, id) WHERE state <> 'succeeded';
                CREATE INDEX IF NOT EXISTS ix_{jobs}_ended ON {jobs} (ended_on_utc) WHERE ended_on_utc IS NOT NULL;
                CREATE INDEX IF NOT EXISTS ix_{jobs}_schedule
                    ON {jobs} (schedule_name, ended_on_utc) WHERE schedule_name IS NOT NULL AND state = 'succeeded';
                """;
    }
}

/// <summary>Version 1 of the job stream: creates the tables, on PostgreSQL or SQLite, each only when it is missing.</summary>
internal sealed class JobTablesMigration : ICodeMigration {
    /// <inheritdoc />
    public string Version => "1";

    /// <inheritdoc />
    public string Description => "Create the job tables";

    /// <inheritdoc />
    public Task ExecuteAsync(MigrationStepContext context, CancellationToken cancellationToken) {
        ArgumentNullException.ThrowIfNull(context);
        return context.ExecuteSqlAsync(
            JobsMigrations.Tables(context, "elarion_jobs", "elarion_job_schedules", "elarion_job_once"), cancellationToken);
    }
}

/// <summary>Version 2 of the job stream: what a job was enqueued for by its resource, and in which trace.</summary>
internal sealed class JobParentAndTraceMigration : ICodeMigration {
    /// <inheritdoc />
    public string Version => "2";

    /// <inheritdoc />
    public string Description => "Keep the resource of a job's parent and its trace";

    /// <inheritdoc />
    public Task ExecuteAsync(MigrationStepContext context, CancellationToken cancellationToken) {
        ArgumentNullException.ThrowIfNull(context);
        return context.ExecuteSqlAsync(JobsMigrations.ParentAndTrace(context, "elarion_jobs"), cancellationToken);
    }
}

/// <summary>Version 3 of the job stream: a job is in the store of its tenant, so no row names one (ADR-0327).</summary>
internal sealed class JobsWithoutTenantMigration : ICodeMigration {
    /// <inheritdoc />
    public string Version => "3";

    /// <inheritdoc />
    public string Description => "Drop the tenant of a job";

    /// <inheritdoc />
    public Task ExecuteAsync(MigrationStepContext context, CancellationToken cancellationToken) {
        ArgumentNullException.ThrowIfNull(context);
        return JobsMigrations.WithoutTenantAsync(context, "elarion_jobs", "elarion_job_once", cancellationToken);
    }
}
