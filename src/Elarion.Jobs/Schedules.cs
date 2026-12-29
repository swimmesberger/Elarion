using Elarion.Abstractions;
using Elarion.Abstractions.Jobs;
using Elarion.Abstractions.MultiTenancy;
using Elarion.Abstractions.Queues;
using Elarion.Abstractions.Substitution;
using Elarion.Sql;
using Elarion.Sql.Stores;
using Elarion.StoredErrorJson;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using EnqueueOutcome = Elarion.Abstractions.Jobs.EnqueueOutcome;

namespace Elarion.Jobs;

/// <summary>
/// A row of <c>elarion_job_schedules</c> (spec 0069) with what the job it last enqueued does and its key, which
/// <see cref="ScheduleRows"/> reads from the job's record and its message.
/// </summary>
[SqlRecord("elarion_job_schedules")]
internal sealed partial record ScheduleRead {
    /// <summary>The job's name the row is kept under.</summary>
    public required string Name { get; init; }

    /// <summary>The time up to which the schedule's times are handled.</summary>
    public required DateTimeOffset HandledUntil { get; init; }

    /// <summary>The job the schedule last enqueued.</summary>
    public Guid? LastJobId { get; init; }

    /// <summary>When an operator paused the schedule.</summary>
    public DateTimeOffset? PausedOnUtc { get; init; }

    /// <summary>Why it was paused.</summary>
    public string? PauseNote { get; init; }

    /// <summary>The name the row's job was renamed to: a forwarding row, which a node of the former version follows.</summary>
    public string? RenamedTo { get; init; }

    /// <summary>What the last job does.</summary>
    [SqlIgnore]
    public ScheduleLastRun LastRun { get; init; }

    /// <summary>The key of the last job.</summary>
    [SqlIgnore]
    public string? LastJobKey { get; init; }
}

/// <summary>What the job a schedule last enqueued does.</summary>
internal enum ScheduleLastRun {
    /// <summary>It ended, or there is none.</summary>
    Ended,

    /// <summary>It waits and has never failed, or was postponed since.</summary>
    Waits,

    /// <summary>It waits for a retry.</summary>
    WaitsForRetry,

    /// <summary>It runs.</summary>
    Runs
}

/// <summary>What a schedule's row needs before its time is handled.</summary>
internal enum ScheduleRowChange {
    /// <summary>The row is there.</summary>
    None,

    /// <summary>No row: the schedule is seen for the first time (FR-009).</summary>
    Insert,

    /// <summary>Only a former name has a row: it moves under the current name and forwards to it (FR-037).</summary>
    Rename,

    /// <summary>The row under the job's name forwards to a name this node knows: a new job took over a former name.</summary>
    Reset
}

/// <summary>What happens to a schedule's time.</summary>
internal enum ScheduleAction {
    /// <summary>No time is due.</summary>
    None,

    /// <summary>The last run goes on under a name with another key: the time waits until it ended.</summary>
    Wait,

    /// <summary>Paused or switched off: the time is handled, nothing is enqueued (FR-018, FR-019).</summary>
    Move,

    /// <summary>The last run still waits and has never failed: it covers the time (FR-014).</summary>
    Cover,

    /// <summary>The last run waits for a retry: it ends as failed, and a run takes its place (FR-015).</summary>
    Overtake,

    /// <summary>The job is enqueued (FR-007).</summary>
    Enqueue
}

/// <summary>
/// What the store does about one schedule now: the row it works on, after the change it needs, and the action.
/// </summary>
/// <param name="Schedule">The schedule as this node reads it.</param>
/// <param name="Row">The row the schedule works on, as it is once <paramref name="Change"/> is made.</param>
/// <param name="Change">What the row needs first.</param>
/// <param name="Former">The former name whose row a rename moves, or the name a reset row forwarded to.</param>
/// <param name="Action">What happens to the time.</param>
/// <param name="PlannedFor">The last time that has passed, which a run is planned for.</param>
internal sealed record ScheduleDecision(
    ResolvedJobSchedule Schedule,
    ScheduleRead Row,
    ScheduleRowChange Change,
    string? Former,
    ScheduleAction Action,
    DateTimeOffset? PlannedFor) {
    /// <summary>Whether the decision writes to the store.</summary>
    public bool Writes => Change != ScheduleRowChange.None
                          || Action is ScheduleAction.Move or ScheduleAction.Cover or ScheduleAction.Overtake
                              or ScheduleAction.Enqueue;

    /// <summary>
    /// Decides for <paramref name="schedule"/> from <paramref name="rows"/>, the store's schedule rows by name.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The row is looked up by the job's name, then by its former names (FR-037). A row under the job's name that forwards
    /// to another is followed only when this node does not know that name: then this is a node of the former version, and
    /// both versions work on one row; a chain of renames is followed to the row that does not forward, and while that row is
    /// not among <paramref name="rows"/> nothing is done, so the forwarding row is never taken for a schedule of its own.
    /// When the node knows it, a new job took over a former name and starts with a schedule of its own. A former name's row
    /// that does not forward yet is moved under the job's name.
    /// </para>
    /// <para>
    /// No next time is stored: the next time is computed from <c>handled_until</c> and this node's definition (FR-010,
    /// FR-012).
    /// </para>
    /// </remarks>
    public static ScheduleDecision Decide(ResolvedJobSchedule schedule, IReadOnlyDictionary<string, ScheduleRead> rows,
        Func<string, bool> knows, DateTimeOffset now) {
        var job = schedule.Job;
        var clock = schedule.Clock;
        ScheduleRead row;
        var change = ScheduleRowChange.None;
        string? former = null;
        if (rows.TryGetValue(job.Name, out var own)) {
            if (own.RenamedTo is not { } target || target == job.Name) {
                row = own;
            }
            else if (knows(target)) {
                change = ScheduleRowChange.Reset;
                former = target;
                row = Fresh(job.Name, clock.FirstHandledUntil(now));
            }
            else if (Forwarded(rows, own) is { } forwarded) {
                row = forwarded;
            }
            else {
                // The chain ends at no row this read holds, or turns back: nothing is done for the schedule until it does.
                return new ScheduleDecision(schedule, own, ScheduleRowChange.None, null, ScheduleAction.None, null);
            }
        }
        else if (job.Aliases.Select(alias => rows.GetValueOrDefault(alias)).FirstOrDefault(static r => r is { RenamedTo: null })
                 is { } moved) {
            change = ScheduleRowChange.Rename;
            former = moved.Name;
            row = moved with { Name = job.Name };
        }
        else {
            change = ScheduleRowChange.Insert;
            row = Fresh(job.Name, clock.FirstHandledUntil(now));
        }

        if (clock.LastDue(row.HandledUntil, now) is not { } planned)
            return new ScheduleDecision(schedule, row, change, former, ScheduleAction.None, null);

        var action = row.PausedOnUtc is not null || !schedule.Enabled ? ScheduleAction.Move
            : row.LastRun == ScheduleLastRun.Waits ? ScheduleAction.Cover
            : row.LastRun == ScheduleLastRun.WaitsForRetry ? ScheduleAction.Overtake
            : row.LastRun == ScheduleLastRun.Runs && row.LastJobKey != job.Key?.Invoke(schedule.Schedule.CreateCommand())
                ? ScheduleAction.Wait
            : ScheduleAction.Enqueue;
        return new ScheduleDecision(schedule, row, change, former, action, planned);
    }

    // The row a chain of forwarding rows ends at, within ScheduleRows.ForwardingHops; null when a row on the way is not in
    // the read or the chain turns back on itself.
    private static ScheduleRead? Forwarded(IReadOnlyDictionary<string, ScheduleRead> rows, ScheduleRead from) {
        var seen = new HashSet<string>(StringComparer.Ordinal) { from.Name };
        var row = from;
        for (var hop = 0; hop < ScheduleRows.ForwardingHops; hop++) {
            if (row.RenamedTo is not { } next || !seen.Add(next) || !rows.TryGetValue(next, out var target)) return null;
            if (target.RenamedTo is null) return target;

            row = target;
        }

        return null;
    }

    private static ScheduleRead Fresh(string name, DateTimeOffset handledUntil) {
        return new ScheduleRead { Name = name, HandledUntil = handledUntil };
    }
}

/// <summary>The statements on <c>elarion_job_schedules</c>, written once for PostgreSQL and SQLite.</summary>
internal static class ScheduleRows {
    private static readonly SqlStatement Columns =
        SqlStatement.Verbatim("s.name, s.handled_until, s.last_job_id, s.paused_on_utc, s.pause_note, s.renamed_to");

    /// <summary>Every row, outside a write transaction: the read of a poll in which a time may be due.</summary>
    public static async Task<Dictionary<string, ScheduleRead>> ReadAllAsync(JobStoreCall store, CancellationToken ct) {
        return await WithLastRunsAsync(store, await store.Session.QueryAsync<ScheduleRead>(
            $"SELECT {Columns} FROM {store.Tables.Schedules} s", ct).ConfigureAwait(false), ct).ConfigureAwait(false);
    }

    /// <summary>
    /// How many forwarding rows are followed from one name to the row that is kept: a job renamed more often than this
    /// between two nodes of a rolling deployment is not a case that happens.
    /// </summary>
    public const int ForwardingHops = 4;

    /// <summary>
    /// The rows of one schedule: those of its names, and the ones they forward to. With <paramref name="lockRows"/> they stay
    /// as they are read until the transaction ends.
    /// </summary>
    public static async Task<Dictionary<string, ScheduleRead>> ReadForAsync(JobStoreCall store, JobDescriptor job, bool lockRows,
        CancellationToken ct) {
        IReadOnlyCollection<string> names = [job.Name, .. job.Aliases];
        var forUpdate = lockRows
                        && StoreDatabase.PostgreSqlOrSqlite(await store.Session.GetConnectionAsync(ct).ConfigureAwait(false),
                            Migrations.JobsMigrations.StoreName) == StoreProvider.PostgreSql
            ? SqlStatement.Verbatim(" FOR UPDATE OF s")
            : SqlStatement.Empty;
        // The last job is read after the lock is held, so it is what the change that held the row before left.
        return await WithLastRunsAsync(store, await store.Session.QueryAsync<ScheduleRead>(
                $"""
                 WITH RECURSIVE chain (name, hops) AS (
                     SELECT f.name, 0 FROM {store.Tables.Schedules} f WHERE f.name IN {names}
                     UNION ALL
                     SELECT f.renamed_to, c.hops + 1
                     FROM chain c JOIN {store.Tables.Schedules} f ON f.name = c.name
                     WHERE f.renamed_to IS NOT NULL AND c.hops < {ForwardingHops}
                 )
                 SELECT {Columns} FROM {store.Tables.Schedules} s
                 WHERE s.name IN (SELECT name FROM chain){forUpdate}
                 """, ct)
            .ConfigureAwait(false), ct).ConfigureAwait(false);
    }

    private static async Task<Dictionary<string, ScheduleRead>> WithLastRunsAsync(JobStoreCall store, List<ScheduleRead> rows,
        CancellationToken ct) {
        Guid[] last = [.. rows.Select(static row => row.LastJobId).OfType<Guid>().Distinct()];
        var jobs = last.Length == 0
            ? []
            : (await store.Session.QueryAsync<JobRow>(
                    $"SELECT {JobTables.Columns} FROM {store.Tables.Jobs} WHERE id IN {last} AND state = {JobStates.Open}", ct)
                .ConfigureAwait(false)).ToDictionary(static job => job.Id);
        var messages = await JobRecords.MessagesAsync(store, jobs.Keys, ct).ConfigureAwait(false);
        return rows.Select(row => row.LastJobId is { } id && jobs.TryGetValue(id, out var job)
                ? row with { LastRun = RunOf(messages.GetValueOrDefault(id)), LastJobKey = job.JobKey }
                : row)
            .ToDictionary(static row => row.Name, StringComparer.Ordinal);
    }

    private static ScheduleLastRun RunOf(MessageInfo? message) {
        return message switch {
            { State: MessageState.Running } => ScheduleLastRun.Runs,
            // A lost worker is no failure of the job, and one that was postponed waits for its time (spec 0092).
            { State: MessageState.Waiting or MessageState.Blocked } => message.Error is null or { Code: QueueErrors.Lost }
                                                                       || message.Postponement?.Reason is not null
                ? ScheduleLastRun.Waits
                : ScheduleLastRun.WaitsForRetry,
            _ => ScheduleLastRun.Ended
        };
    }

    /// <summary>Makes the change <paramref name="decision"/> needs; <see langword="false"/> when another writer got there first.</summary>
    public static async Task<bool> ChangeAsync(ISqlStatementSession session, JobTables tables, ScheduleDecision decision,
        CancellationToken ct) {
        var row = decision.Row;
        switch (decision.Change) {
            case ScheduleRowChange.Insert:
            case ScheduleRowChange.Rename:
                var inserted = await session.ExecuteAsync(
                        $"""
                         INSERT INTO {tables.Schedules} (name, handled_until, last_job_id, paused_on_utc, pause_note,
                                                            renamed_to)
                         VALUES ({row.Name}, {row.HandledUntil}, {row.LastJobId}, {row.PausedOnUtc}, {row.PauseNote}, NULL)
                         ON CONFLICT (name) DO NOTHING
                         """,
                        ct)
                    .ConfigureAwait(false);
                if (inserted == 0) return false;

                // The former name's row stays and forwards, so a node of the former version works on this row too, and a
                // deployment that is rolled back keeps its schedule (FR-038).
                if (decision.Change == ScheduleRowChange.Rename)
                    await session.ExecuteAsync(
                            $"UPDATE {tables.Schedules} SET renamed_to = {row.Name} WHERE name = {decision.Former}", ct)
                        .ConfigureAwait(false);
                return true;
            case ScheduleRowChange.Reset:
                return await session.ExecuteAsync(
                           $"""
                            UPDATE {tables.Schedules}
                            SET handled_until = {row.HandledUntil}, last_job_id = NULL, paused_on_utc = NULL,
                                pause_note = NULL, renamed_to = NULL
                            WHERE name = {row.Name} AND renamed_to = {decision.Former}
                            """,
                           ct)
                       .ConfigureAwait(false) == 1;
            default:
                return true;
        }
    }

    /// <summary>Sets the time up to which the row's times are handled, and the job it enqueued when it did.</summary>
    public static Task<int> HandledAsync(ISqlStatementSession session, JobTables tables, string name, DateTimeOffset now,
        Guid? lastJobId, CancellationToken ct) {
        return lastJobId is { } id
            ? session.ExecuteAsync(
                $"UPDATE {tables.Schedules} SET handled_until = {now}, last_job_id = {id} WHERE name = {name}", ct)
            : session.ExecuteAsync($"UPDATE {tables.Schedules} SET handled_until = {now} WHERE name = {name}", ct);
    }
}

/// <summary>
/// The schedules of the composed jobs as this node reads them now (FR-005, FR-006): resolved through the variable source
/// on every poll, parsed again only when a resolved value changed, so a changed configuration value applies without a
/// restart. A value that turns invalid while the application runs is logged, and the last valid definition goes on.
/// </summary>
internal sealed class JobScheduleSet(JobCatalog catalog, IVariableSource variables, ILogger logger) {
    private readonly JobDescriptor[] _jobs = [.. catalog.All.Where(static job => job.Schedule is not null)];
    private readonly Dictionary<string, (string Signature, ResolvedJobSchedule? Resolved)> _current =
        new(StringComparer.Ordinal);
    private readonly Lock _lock = new();

    /// <summary>Whether any composed job has a schedule.</summary>
    public bool Any => _jobs.Length > 0;

    /// <summary>
    /// Resolves every schedule as the host starts, and refuses the start with a value the build would have rejected
    /// (FR-005).
    /// </summary>
    /// <exception cref="InvalidOperationException">A schedule cannot be used; the message names each.</exception>
    public void Validate() {
        var problems = new List<string>();
        foreach (var job in _jobs) {
            try {
                ResolvedJobSchedule.Resolve(job, variables);
            }
            catch (FormatException ex) {
                problems.Add(ex.Message);
            }
        }

        if (problems.Count > 0)
            throw new InvalidOperationException("The job worker cannot start:"
                                                + string.Concat(problems.Select(static p => Environment.NewLine + "- " + p)));
    }

    /// <summary>The schedules as configured now; one whose configuration never was valid is left out.</summary>
    public IReadOnlyList<ResolvedJobSchedule> Current() {
        if (_jobs.Length == 0) return [];

        var resolved = new List<ResolvedJobSchedule>(_jobs.Length);
        lock (_lock) {
            foreach (var job in _jobs) {
                var signature = ResolvedJobSchedule.Signature(job.Schedule!, variables);
                if (_current.TryGetValue(job.Name, out var known) && known.Signature == signature) {
                    if (known.Resolved is { } same) resolved.Add(same);
                    continue;
                }

                ResolvedJobSchedule? next;
                try {
                    next = ResolvedJobSchedule.Resolve(job, variables);
                }
                catch (FormatException ex) {
                    logger.LogError(ex, "The schedule of the job {JobName} is configured with a value it cannot use; the "
                                        + "last valid definition goes on.", job.Name);
                    next = known.Resolved;
                }

                _current[job.Name] = (signature, next);
                if (next is not null) resolved.Add(next);
            }
        }

        return resolved;
    }
}

/// <summary>
/// Handles a time of one schedule that is due (spec 0069), in a transaction of its own. It reads the schedule's rows locked and
/// decides on them again, so of the nodes that see the same time one handles it (FR-007).
/// </summary>
/// <remarks>
/// A run that still waits and has never failed covers a time that comes due: its <c>planned_for</c> moves to the time,
/// and <c>handled_until</c> moves too, or the time would stay due and add a run as soon as the waiting one starts
/// (FR-014). One that waits for a retry ends as failed, and a new run takes its place (FR-015). The enqueue goes through
/// the code of every enqueue, so the job's <c>WhenWaiting</c> holds.
/// </remarks>
internal static class ScheduleStep {
    /// <summary>Handles the times of <paramref name="schedule"/> that are due by <paramref name="now"/>.</summary>
    /// <returns>
    /// The rows as the step left them, for the node's copy, and the job it enqueued; <see langword="null"/> when another writer
    /// got there first, and the next poll decides again.
    /// </returns>
    public static async Task<ScheduleStepResult?> RunAsync(JobStoreCall store, ResolvedJobSchedule schedule, Func<string, bool> knows,
        DateTimeOffset now, CancellationToken ct) {
        await using var unit = await store.BeginAsync(ct).ConfigureAwait(false);
        var rows = await ScheduleRows.ReadForAsync(store, schedule.Job, lockRows: true, ct).ConfigureAwait(false);
        var decision = ScheduleDecision.Decide(schedule, rows, knows, now);
        if (!decision.Writes) return new ScheduleStepResult([.. rows.Values], null);

        if (await ApplyAsync(store, decision, now, ct).ConfigureAwait(false) is not { } row) return null;

        await unit.CommitAsync(ct).ConfigureAwait(false);
        return new ScheduleStepResult(
            decision.Change == ScheduleRowChange.Rename ? [row, rows[decision.Former!] with { RenamedTo = row.Name }] : [row],
            row.LastJobId != decision.Row.LastJobId ? row.LastJobId : null);
    }

    // The row as written, or null when another writer changed it first.
    private static async Task<ScheduleRead?> ApplyAsync(JobStoreCall store, ScheduleDecision decision, DateTimeOffset now,
        CancellationToken ct) {
        if (!await ScheduleRows.ChangeAsync(store.Session, store.Tables, decision, ct).ConfigureAwait(false)) return null;

        var row = decision.Row;
        switch (decision.Action) {
            case ScheduleAction.Move:
                await ScheduleRows.HandledAsync(store.Session, store.Tables, row.Name, now, null, ct).ConfigureAwait(false);
                return row with { HandledUntil = now };
            case ScheduleAction.Cover:
                // Written as it is, the message is held: it still waits, and starts only after this commits.
                if (await store.Queue.RewriteAsync(row.LastJobId!.Value, static body => body, ct).ConfigureAwait(false) == MessageChange.Made) {
                    await store.Session.ExecuteAsync(
                            $"UPDATE {store.Tables.Jobs} SET planned_for = {decision.PlannedFor} WHERE id = {row.LastJobId}", ct)
                        .ConfigureAwait(false);
                    await ScheduleRows.HandledAsync(store.Session, store.Tables, row.Name, now, null, ct).ConfigureAwait(false);
                    return row with { HandledUntil = now };
                }

                // Cancelled or started meanwhile: a run of its own then.
                break;
            case ScheduleAction.Overtake:
                await OvertakeAsync(store, row.LastJobId!.Value, ct).ConfigureAwait(false);
                break;
            case ScheduleAction.Enqueue:
                break;
            default:
                return row;
        }

        var jobs = store.Services.GetRequiredService<SqlJobs>();
        var job = decision.Schedule.Job;
        var command = decision.Schedule.Schedule.CreateCommand();
        // Under a store per tenant the job is the tenant's, as one a caller of the tenant enqueued; on a host with one
        // database it runs in no tenant (FR-022, FR-024).
        var jobRow = jobs.NewRow(job, command, now, null, store.Key.Length == 0 ? null : store.Key) with {
            PlannedFor = decision.PlannedFor, ScheduleName = row.Name
        };
        var enqueued = await jobs.EnqueueAsync(store, job, jobRow, command, now, null, ct).ConfigureAwait(false);
        // A rule kept, replaced or merged into a waiting job: that job now is the schedule's run.
        if (enqueued.Outcome != EnqueueOutcome.Created)
            await store.Session.ExecuteAsync(
                    $"""
                     UPDATE {store.Tables.Jobs} SET planned_for = {decision.PlannedFor}, schedule_name = {row.Name}
                     WHERE id = {enqueued.Id}
                     """,
                    ct)
                .ConfigureAwait(false);
        await ScheduleRows.HandledAsync(store.Session, store.Tables, row.Name, now, enqueued.Id, ct).ConfigureAwait(false);
        return row with {
            HandledUntil = now, LastJobId = enqueued.Id, LastRun = ScheduleLastRun.Waits, LastJobKey = jobRow.JobKey
        };
    }

    // The queue ends the message as cancelled; for an operator the run failed, and its record says of what.
    private static async Task OvertakeAsync(JobStoreCall store, Guid id, CancellationToken ct) {
        if (await store.Queue.CancelWaitingAsync(id, ct).ConfigureAwait(false) != MessageChange.Made) return;

        var row = await store.Session.QueryFirstOrDefaultAsync<JobChangeRow>(
                $"""
                 UPDATE {store.Tables.Jobs} SET state = {JobStates.Failed}, error = {Overtaken} WHERE id = {id}
                 RETURNING {JobChangeRow.Columns}
                 """,
                ct)
            .ConfigureAwait(false);
        if (row is null) return;

        store.Changed(JobChange.Of(row, JobState.Failed, store.Key));
        if (JobTelemetry.IsObserved)
            JobsCommitted.Measured(store.Session, store.Services,
                new JobMeasure(id, row.Name, row.Queue, JobStates.Failed, null));
    }

    private static readonly string Overtaken = StoredError.Write(AppError.Internal(
        "The next time of its schedule came due while the job waited for a retry; a new run took its place.",
        JobErrors.Overtaken));
}

/// <summary>What the step of one schedule did.</summary>
/// <param name="Rows">The schedule's rows after it.</param>
/// <param name="Enqueued">The job it enqueued, or <see langword="null"/>.</param>
internal sealed record ScheduleStepResult(IReadOnlyList<ScheduleRead> Rows, Guid? Enqueued);

/// <summary>A variable source that knows no value: a placeholder takes its default.</summary>
internal sealed class EmptyVariables : IVariableSource {
    /// <summary>The one instance.</summary>
    public static readonly EmptyVariables Instance = new();

    /// <inheritdoc />
    public bool TryGetValue(string key, out string? value) {
        value = null;
        return false;
    }
}

/// <summary>
/// <see cref="ISchedules"/> on the scope's SQL session (spec 0069, FR-017 to FR-020): reads and changes the rows of the
/// store the scope is in, by the job's current or former name.
/// </summary>
/// <remarks>
/// <para>
/// Where the host keeps stores apart, a scope with a label answers for the schedules of the jobs kept in its store, and a
/// scope without one for those of the application's own store (spec 0070, FR-006), in a scope on that store.
/// </para>
/// <para>
/// A change runs in the caller's transaction, or in one of its own, and reads the schedule's rows locked, as
/// <see cref="ScheduleStep"/> does, so a pause and a node that handles the same time follow each other. A row a schedule never had is created
/// first, as the step would create it. A pause leaves a job that already waits alone: it runs; cancel it with
/// <see cref="IJobs.CancelAsync"/>.
/// </para>
/// </remarks>
internal sealed class SqlSchedules(
    JobCatalog catalog,
    TimeProvider time,
    IServiceProvider services,
    IVariableSource? variables = null) : ISchedules {
    private const int Rounds = 5;

    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<ScheduleInfo>> ListAsync(CancellationToken ct = default) {
        await using var store = Open();
        var rows = await ScheduleRows.ReadAllAsync(store, ct).ConfigureAwait(false);
        return Describe(rows, time.GetUtcNow());
    }

    /// <summary>
    /// The schedules of the jobs kept in the scope's store, by name, from <paramref name="rows"/>, the store's schedule
    /// rows: what <see cref="ListAsync"/> answers, for a caller that read the rows itself (<c>jobs status</c>).
    /// </summary>
    internal IReadOnlyList<ScheduleInfo> Describe(IReadOnlyDictionary<string, ScheduleRead> rows, DateTimeOffset now) {
        return [.. catalog.All.Where(job => job.Schedule is not null && Belongs(job))
            .OrderBy(static job => job.Name, StringComparer.Ordinal)
            .Select(job => Info(job, rows, now))];
    }

    /// <inheritdoc />
    public async ValueTask<ScheduleInfo?> GetAsync(string name, CancellationToken ct = default) {
        if (Scheduled(name) is not { } job) return null;

        await using var store = Open();
        var rows = await ScheduleRows.ReadForAsync(store, job, lockRows: false, ct).ConfigureAwait(false);
        return Info(job, rows, time.GetUtcNow());
    }

    /// <inheritdoc />
    public async ValueTask<bool> PauseAsync(string name, string? note = null, CancellationToken ct = default) {
        if (Scheduled(name) is not { } job) return false;

        var now = time.GetUtcNow();
        // A paused schedule keeps the time of its first pause, when its runs stopped, and takes the new note.
        await using var store = await OpenToWriteAsync(ct).ConfigureAwait(false);
        await ChangeAsync(store, job, row => store.Session.ExecuteAsync(
            $"""
             UPDATE {store.Tables.Schedules} SET paused_on_utc = coalesce(paused_on_utc, {now}), pause_note = {note}
             WHERE name = {row.Name} AND renamed_to IS NULL
             """,
            ct), ct).ConfigureAwait(false);
        return true;
    }

    /// <inheritdoc />
    public async ValueTask<bool> ResumeAsync(string name, CancellationToken ct = default) {
        if (Scheduled(name) is not { } job) return false;

        var now = time.GetUtcNow();
        // The times that passed while it was paused are handled: a resume runs the next time, not one of the past (FR-019).
        await using var store = await OpenToWriteAsync(ct).ConfigureAwait(false);
        await ChangeAsync(store, job, row => store.Session.ExecuteAsync(
            $"""
             UPDATE {store.Tables.Schedules}
             SET paused_on_utc = NULL, pause_note = NULL, handled_until = {(row.HandledUntil > now ? row.HandledUntil : now)}
             WHERE name = {row.Name} AND renamed_to IS NULL
             """,
            ct), ct).ConfigureAwait(false);
        return true;
    }

    /// <inheritdoc />
    public async ValueTask<EnqueuedJob?> RunNowAsync(string name, CancellationToken ct = default) {
        if (Scheduled(name) is not { } job) return null;

        var now = time.GetUtcNow();
        EnqueuedJob? enqueued = null;
        await using var store = await OpenToWriteAsync(ct).ConfigureAwait(false);
        await ChangeAsync(store, job, async row => {
            var jobs = store.Services.GetRequiredService<SqlJobs>();
            var command = job.Schedule!.CreateCommand();
            var jobRow = jobs.NewRow(job, command, now, SqlJobs.UserOf(services), store.Key.Length == 0 ? null : store.Key) with {
                ScheduleName = row.Name
            };
            enqueued = await jobs.EnqueueAsync(store, job, jobRow, command, now, null, ct).ConfigureAwait(false);
            if (enqueued.Outcome != EnqueueOutcome.Created)
                await store.Session.ExecuteAsync(
                        $"UPDATE {store.Tables.Jobs} SET schedule_name = {row.Name} WHERE id = {enqueued.Id}", ct)
                    .ConfigureAwait(false);
            // The run is the schedule's last: a time that comes due while it waits is covered by it (FR-014).
            return await store.Session.ExecuteAsync(
                    $"""
                     UPDATE {store.Tables.Schedules} SET last_job_id = {enqueued.Id}
                     WHERE name = {row.Name} AND renamed_to IS NULL
                     """,
                    ct)
                .ConfigureAwait(false);
        }, ct).ConfigureAwait(false);
        return enqueued;
    }

    // A schedule of a job kept in another store does not exist for this scope (spec 0070, FR-006).
    private JobDescriptor? Scheduled(string name) {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        return catalog.TryGetByName(name, out var job) && job.Schedule is not null && Belongs(job) ? job : null;
    }

    private bool Belongs(JobDescriptor job) {
        return JobStores.BelongsIn(job, JobStores.ReadsOwnStore(services), services.GetService(typeof(IStoreLoop)) is not null);
    }

    // The store the scope's calls work on: its own, or the application's own in a scope without a label.
    private JobStoreCall Open() {
        return JobStores.Open(services, JobStores.ReadsOwnStore(services), noTenant: true);
    }

    private ValueTask<JobStoreCall> OpenToWriteAsync(CancellationToken ct) {
        return JobStores.OpenToWriteAsync(services, JobStores.ReadsOwnStore(services), ct, noTenant: true);
    }

    private ScheduleInfo Info(JobDescriptor job, IReadOnlyDictionary<string, ScheduleRead> rows, DateTimeOffset now) {
        var schedule = job.Schedule!;
        ResolvedJobSchedule? resolved;
        try {
            resolved = ResolvedJobSchedule.Resolve(job, Variables);
        }
        catch (FormatException) {
            resolved = null;
        }

        if (resolved is null)
            return new ScheduleInfo {
                Name = job.Name, Cron = schedule.Cron, TimeZone = schedule.TimeZone, Every = schedule.Every, IsEnabled = false
            };

        var row = ScheduleDecision.Decide(resolved, rows, Knows, now).Row;
        var paused = row.PausedOnUtc is not null;
        var stored = rows.ContainsKey(row.Name);
        return new ScheduleInfo {
            Name = job.Name,
            Cron = resolved.Clock.Cron,
            TimeZone = resolved.Clock.TimeZone,
            Every = resolved.Clock.Every,
            IsEnabled = resolved.Enabled,
            NextAt = paused || !resolved.Enabled ? null : resolved.Clock.Next(row.HandledUntil),
            HandledUntil = stored ? row.HandledUntil : null,
            LastJobId = row.LastJobId,
            PausedAt = row.PausedOnUtc,
            PauseNote = row.PauseNote
        };
    }

    private IVariableSource Variables => variables ?? EmptyVariables.Instance;

    private bool Knows(string name) {
        return catalog.TryGetByName(name, out _);
    }

    // Reads the schedule's rows locked, makes the change its row needs, and writes; a writer that got there first sends it
    // round again.
    private async Task ChangeAsync(JobStoreCall store, JobDescriptor job, Func<ScheduleRead, Task<int>> write, CancellationToken ct) {
        var resolved = ResolvedJobSchedule.Resolve(job, Variables);
        await using var unit = await store.BeginAsync(ct).ConfigureAwait(false);
        for (var round = 0; round < Rounds; round++) {
            var rows = await ScheduleRows.ReadForAsync(store, job, lockRows: true, ct).ConfigureAwait(false);
            var decision = ScheduleDecision.Decide(resolved, rows, Knows, time.GetUtcNow());
            if (!await ScheduleRows.ChangeAsync(store.Session, store.Tables, decision, ct).ConfigureAwait(false)) continue;

            if (await write(decision.Row).ConfigureAwait(false) == 0) continue;

            await unit.CommitAsync(ct).ConfigureAwait(false);
            return;
        }

        throw new InvalidOperationException($"The schedule of the job '{job.Name}' kept changing under the call; try again.");
    }
}
