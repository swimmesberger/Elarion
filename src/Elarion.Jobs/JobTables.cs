using Elarion.Abstractions.Coordination;
using Elarion.Sql;

namespace Elarion.Jobs;

/// <summary>
/// The table names of one job store (spec 0070): the store's own statements take them from here, so one set of
/// statements serves both sets of tables. <see cref="Default"/> is every store's but the application's own where the host
/// keeps stores apart, which has <see cref="Own"/>: the database commands that build a throwaway database run both
/// migration streams on one database, so the own store's tables have names of their own.
/// </summary>
/// <remarks>
/// A name is spliced as a trusted fragment, as the generated <c>Table</c> of a record is, so a statement on
/// <see cref="Default"/> sends the same text it sent before the tables had a second set. The generated statements of
/// <see cref="JobRow"/> name <c>elarion_jobs</c>; the code uses them on <see cref="Default"/> only and writes its own text
/// for <see cref="Own"/>.
/// </remarks>
internal sealed class JobTables {
    /// <summary>The tables of a store on one database and of a tenant's store.</summary>
    public static readonly JobTables Default = new(
        JobRow.Table,
        SqlStatement.Verbatim("elarion_job_workers"),
        SqlStatement.Verbatim("elarion_job_schedules"),
        SqlStatement.Verbatim("elarion_job_once"),
        SqlStatement.Verbatim("elarion_job_queue_pauses"),
        SqlStatement.Verbatim("elarion_job_queue_holds"),
        JobStatements.ClaimLockText,
        isDefault: true);

    /// <summary>The tables of the application's own store, where the host keeps stores apart (the tenant catalog).</summary>
    public static readonly JobTables Own = new(
        SqlStatement.Verbatim("elarion_catalog_jobs"),
        SqlStatement.Verbatim("elarion_catalog_job_workers"),
        SqlStatement.Verbatim("elarion_catalog_job_schedules"),
        SqlStatement.Verbatim("elarion_catalog_job_once"),
        SqlStatement.Verbatim("elarion_catalog_job_queue_pauses"),
        SqlStatement.Verbatim("elarion_catalog_job_queue_holds"),
        AdvisoryLockKey.FrameworkText("elarion.jobs.claim", "own"),
        isDefault: false);

    private JobTables(SqlStatement jobs, SqlStatement workers, SqlStatement schedules, SqlStatement once,
        SqlStatement queuePauses, SqlStatement queueHolds, string claimLock, bool isDefault) {
        Jobs = jobs;
        QueuePauses = queuePauses;
        QueueHolds = queueHolds;
        ClaimLock = claimLock;
        Workers = workers;
        Schedules = schedules;
        Once = once;
        IsDefault = isDefault;
    }

    /// <summary>The jobs.</summary>
    public SqlStatement Jobs { get; }

    /// <summary>The workers and their leases.</summary>
    public SqlStatement Workers { get; }

    /// <summary>The schedules.</summary>
    public SqlStatement Schedules { get; }

    /// <summary>The once-keys of enqueues.</summary>
    public SqlStatement Once { get; }

    /// <summary>The paused queues (spec 0082): a row per queue no claim takes a job of until it is resumed.</summary>
    public SqlStatement QueuePauses { get; }

    /// <summary>
    /// The held queues (spec 0092): a row per queue no claim takes a job of until its time passed, because a job answered
    /// that the service its queue calls is busy.
    /// </summary>
    public SqlStatement QueueHolds { get; }

    /// <summary>
    /// That a claim may start jobs of <paramref name="queue"/> at <paramref name="now"/>, as more of a <c>WHERE</c>: the
    /// queue is neither paused nor held, by the primary keys of two tables that are empty on almost every host. Every
    /// statement that looks for due jobs takes it from here.
    /// </summary>
    public SqlStatement QueueIsOpen(SqlStatement queue, DateTimeOffset now) {
        return new SqlStatement(
            $"""
              AND NOT EXISTS (SELECT 1 FROM {QueuePauses} p WHERE p.queue = {queue})
              AND NOT EXISTS (SELECT 1 FROM {QueueHolds} h WHERE h.queue = {queue} AND h.held_until > {now})
             """);
    }

    /// <summary>
    /// The text of the claim's advisory lock on PostgreSQL: the application's own store has a lock of its own, so its
    /// claims never wait for those of a tenant's store that shares its database.
    /// </summary>
    public string ClaimLock { get; }

    /// <summary>Whether these are the tables the generated statements of <see cref="JobRow"/> name.</summary>
    public bool IsDefault { get; }

    /// <summary>The job with <paramref name="id"/>, or <see langword="null"/>: the generated read on <see cref="Default"/>.</summary>
    public async Task<JobRow?> FindAsync(ISqlStatementSession session, Guid id, CancellationToken ct) {
        if (IsDefault) return await session.FindAsync(JobRow.ByKey(id), ct).ConfigureAwait(false);

        return await session.QueryFirstOrDefaultAsync<JobRow>(
                $"SELECT {JobStatements.Columns} FROM {Jobs} WHERE id = {id}", ct)
            .ConfigureAwait(false);
    }

    /// <summary>Inserts <paramref name="row"/>: the generated insert on <see cref="Default"/>.</summary>
    public async Task InsertAsync(ISqlStatementSession session, JobRow row, CancellationToken ct) {
        if (IsDefault) {
            await session.InsertAsync(row, ct).ConfigureAwait(false);
            return;
        }

        await session.ExecuteAsync(Insert(row), ct).ConfigureAwait(false);
    }

    /// <summary>The insert of <paramref name="row"/>, for a statement that goes on (<c>ON CONFLICT</c>).</summary>
    public SqlStatement Insert(JobRow row) {
        return Insert([row]);
    }

    /// <summary>The insert of all <paramref name="rows"/> in one statement: the deliveries of one event.</summary>
    public SqlStatement Insert(IReadOnlyList<JobRow> rows) {
        var values = Values(rows[0]);
        for (var index = 1; index < rows.Count; index++) values += new SqlStatement($", {Values(rows[index])}");

        return new SqlStatement(
            $"""
             INSERT INTO {Jobs} (id, name, job_key, queue, command, state, single_waiting, due_on_utc, attempt,
                 failures, losses, worker_id, cancel_requested, enqueued_on_utc, started_on_utc, ended_on_utc, error,
                 trace_parent, enqueued_by, tenant_id, planned_for, schedule_name, parent_id, role, order_no,
                 order_continues)
             VALUES {values}
             """);
    }

    private static SqlStatement Values(JobRow row) {
        return new SqlStatement(
            $"""
             ({row.Id}, {row.Name}, {row.JobKey}, {row.Queue}, {row.Command}, {row.State}, {row.SingleWaiting},
                 {row.DueOnUtc}, 0, 0, 0, NULL, {false}, {row.EnqueuedOnUtc}, NULL, NULL, NULL, {row.TraceParent},
                 {row.EnqueuedBy}, {row.TenantId}, {row.PlannedFor}, {row.ScheduleName}, {row.ParentId},
                 {row.Role}, {row.OrderNo}, {row.OrderContinues})
             """);
    }
}
