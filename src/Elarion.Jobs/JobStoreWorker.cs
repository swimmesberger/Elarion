using System.Data.Common;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Elarion.Abstractions.Jobs;
using Elarion.Abstractions.Pipeline;
using Elarion.Sql;
using Elarion.Sql.Stores;
using Microsoft.Extensions.DependencyInjection;

namespace Elarion.Jobs;

/// <summary>
/// This process's worker in one store (ADR-0221, ADR-0164): its row in <c>elarion_job_workers</c>, which holds the
/// lease, and the statements of the claim, the sweep and the renewal. On a host with one database there is one; under a
/// store per tenant one per tenant store the node serves.
/// </summary>
/// <remarks>
/// <para>
/// The lease is on the worker's row, never on a job's: a transactional job writes its own row to finish, and a lease
/// renewed there would make it fail under repeatable read or serializable.
/// </para>
/// <para>
/// A takeover has two steps. A sweep marks a worker whose lease expired as suspected; a renewal clears the mark; a later
/// sweep that finds the mark older than <see cref="JobTimings.SuspectWait"/> and the lease still expired deletes the
/// worker's row, and its running jobs, now without a worker, are moved by their rules. On SQLite a transaction longer
/// than the lease keeps a healthy worker from renewing, and one step would take its live jobs.
/// </para>
/// </remarks>
internal sealed class JobStoreWorker(
    string key, IServiceScopeFactory scopes, StoreProvider provider, JobTables? tables = null,
    JobChangeFeed? changes = null, JobEnds? ends = null, JobRoles? roles = null) {
    private long _lastRenewed = Stopwatch.GetTimestamp();
    private volatile bool _renewalFailed;
    private DateTimeOffset _lastUnknownCheck = DateTimeOffset.MinValue;
    private long? _lastOrderCheck;
    private int _orderMisses;
    private readonly Lock _registration = new();
    // Spec 0093: whose turn it is among the queues of one priority, by the jobs this node started in this store.
    private readonly QueueShares _shares = new();
    // ADR-0260: where the last shared claim of a queue found work, and the queues in which a job with a key was seen.
    private readonly Dictionary<string, QueueStart> _starts = new(StringComparer.Ordinal);
    private readonly HashSet<string> _keyedQueues = new(StringComparer.Ordinal);

    /// <summary>The tenant of the store, or empty on a host with one database.</summary>
    public string Key { get; } = key;

    /// <summary>The store's scopes: inside its tenant under a store per tenant.</summary>
    public IServiceScopeFactory Scopes { get; } = scopes;

    public StoreProvider Provider { get; } = provider;

    /// <summary>The store's tables: the application's own store has names of its own (spec 0070).</summary>
    public JobTables Tables { get; } = tables ?? JobTables.Default;

    /// <summary>Where the store's runs and claims tell the changes of jobs (spec 0082); <see langword="null"/> or off without client events.</summary>
    public JobChangeFeed? Changes { get; } = changes is { IsActive: true } ? changes : null;

    /// <summary>The worker's id in this store; a new one after the worker was given up.</summary>
    public Guid WorkerId { get; private set; }

    /// <summary>Whether the worker has a row in the store.</summary>
    public bool IsRegistered { get; private set; }

    /// <summary>The renewal that runs, if any.</summary>
    public Task? Renewal { get; set; }

    /// <summary>
    /// This node's copy of the store's schedule rows (spec 0069), read when a time may be due and patched with what the
    /// schedule step wrote; <see langword="null"/> before the first read. A poll in which no time is due by the copy sends
    /// no statement for schedules.
    /// </summary>
    public Dictionary<string, ScheduleRead>? ScheduleRows { get; set; }

    private readonly Dictionary<string, DateTimeOffset> _scheduleHeld = new(StringComparer.Ordinal);
    private int _scheduleReads;
    private int _polls;

    /// <summary>How many polls looked into this store, for the tests that a hint wakes its store only (spec 0073).</summary>
    public int Polls => Volatile.Read(ref _polls);

    /// <summary>Counts a poll of this store.</summary>
    public void CountPoll() {
        Interlocked.Increment(ref _polls);
    }

    /// <summary>How often this store's schedule rows were read, for the tests that a poll with nothing due reads none.</summary>
    public int ScheduleReads => Volatile.Read(ref _scheduleReads);

    /// <summary>Whether the schedule of <paramref name="name"/> waits after an error it could not be handled with.</summary>
    public bool ScheduleHeld(string name, DateTimeOffset now) {
        lock (_scheduleHeld) {
            if (!_scheduleHeld.TryGetValue(name, out var until)) return false;
            if (until > now) return true;

            _scheduleHeld.Remove(name);
            return false;
        }
    }

    /// <summary>Holds the schedule of <paramref name="name"/> until <paramref name="until"/>.</summary>
    public void HoldSchedule(string name, DateTimeOffset until) {
        lock (_scheduleHeld) _scheduleHeld[name] = until;
    }

    /// <summary>Reads every schedule row of the store, outside a write transaction, into <see cref="ScheduleRows"/>.</summary>
    public async Task<Dictionary<string, ScheduleRead>> ReadSchedulesAsync(CancellationToken ct) {
        Interlocked.Increment(ref _scheduleReads);
        await using var scope = Scopes.CreateAsyncScope();
        var rows = await Jobs.ScheduleRows.ReadAllAsync(scope.ServiceProvider.GetRequiredService<ISqlSession>(), Tables, ct)
            .ConfigureAwait(false);
        ScheduleRows = rows;
        return rows;
    }

    /// <summary>Whether the worker cancelled its runs because it could not renew, and claims nothing until it can.</summary>
    public bool LeaseLapsed { get; private set; }

    /// <summary>
    /// Whether <paramref name="workerId"/> still holds the lease, as far as this process knows: the store's current
    /// worker, renewed within the lease.
    /// </summary>
    public bool HoldsLease(Guid workerId, JobTimings timings) {
        return IsRegistered && workerId == WorkerId && !LeaseLapsed
               && Stopwatch.GetElapsedTime(Interlocked.Read(ref _lastRenewed)) < timings.LeaseDuration;
    }

    /// <summary>
    /// Whether the worker must cancel its runs (FR-035): no renewal within the lease, and either the database is
    /// PostgreSQL, where a renewal that hangs is a failure, or the last renewal failed. On SQLite a renewal that waits
    /// for another transaction's write lock is no failure: nobody else can write either.
    /// </summary>
    public bool MustLetGo(JobTimings timings) {
        if (!IsRegistered || LeaseLapsed) return false;

        return Stopwatch.GetElapsedTime(Interlocked.Read(ref _lastRenewed)) >= timings.LeaseDuration
               && (Provider == StoreProvider.PostgreSql || _renewalFailed);
    }

    /// <summary>
    /// Whether the lease is due for renewal: <see cref="JobTimings.RenewInterval"/> since the last renewal that got
    /// through, by the renewal loop or by a claim, whichever came first.
    /// </summary>
    public bool RenewalDue(JobTimings timings) {
        return Stopwatch.GetElapsedTime(Interlocked.Read(ref _lastRenewed)) >= timings.RenewInterval;
    }

    public void LetGo() {
        LeaseLapsed = true;
    }

    public bool UnknownCheckDue(DateTimeOffset now, JobTimings timings) {
        if (now - _lastUnknownCheck < timings.UnknownCheckInterval) return false;

        _lastUnknownCheck = now;
        return true;
    }

    /// <summary>
    /// Frees the first jobs of ordered keys that are still blocked (<see cref="JobOrder.FreeBlockedAsync"/>) when it is
    /// time: at the first poll, after a transaction of this node that may have left one
    /// (<see cref="JobWakeUp.OrderMisses"/>), and by the interval, for those of other nodes. By the process's clock, not
    /// the application's, which a test may move.
    /// </summary>
    public async Task FreeBlockedWhenDueAsync(int misses, JobTimings timings, CancellationToken ct) {
        if (_lastOrderCheck is { } last && misses == _orderMisses
                                        && Stopwatch.GetElapsedTime(last) < timings.OrderCheckInterval)
            return;

        await FreeBlockedAsync(ct).ConfigureAwait(false);
        _lastOrderCheck = Stopwatch.GetTimestamp();
        _orderMisses = misses;
    }

    /// <inheritdoc cref="JobOrder.FreeBlockedAsync" />
    public async Task<int> FreeBlockedAsync(CancellationToken ct) {
        await using var scope = Scopes.CreateAsyncScope();
        return await JobOrder.FreeBlockedAsync(scope.ServiceProvider.GetRequiredService<ISqlSession>(), Provider, Tables, ct)
            .ConfigureAwait(false);
    }

    /// <summary>Inserts the worker's row, with a new id, holding the lease.</summary>
    public async Task RegisterAsync(JobTimings timings, CancellationToken ct) {
        var id = Guid.CreateVersion7();
        var stamp = Stopwatch.GetTimestamp();
        await using var scope = Scopes.CreateAsyncScope();
        var session = scope.ServiceProvider.GetRequiredService<ISqlSession>();
        var node = $"{Environment.MachineName}/{Environment.ProcessId}";
        await session.ExecuteAsync(
                $"""
                 INSERT INTO {Tables.Workers} (id, node, started_on_utc, lease_until, suspected_on)
                 VALUES ({id}, {node}, {DateTimeOffset.UtcNow}, {JobStatements.LeaseClock(Provider, timings.LeaseDuration)}, NULL)
                 """,
                ct)
            .ConfigureAwait(false);
        lock (_registration) {
            WorkerId = id;
            IsRegistered = true;
            LeaseLapsed = false;
            _renewalFailed = false;
            Interlocked.Exchange(ref _lastRenewed, stamp);
        }
    }

    // A renewal counts for the worker it renewed: one that came back after the worker was given up and registered anew
    // must not move the new registration's clock.
    private void Renewed(Guid workerId, long stamp) {
        lock (_registration) {
            if (WorkerId != workerId) return;

            Interlocked.Exchange(ref _lastRenewed, stamp);
            _renewalFailed = false;
        }
    }

    /// <summary>
    /// The store gave the worker <paramref name="workerId"/> up: its row is gone, and the next poll registers a new one.
    /// An answer about an id the worker no longer has changes nothing: a renewal that came back late must not give up the
    /// registration a poll made meanwhile.
    /// </summary>
    /// <returns>Whether <paramref name="workerId"/> was the current worker.</returns>
    public bool GivenUp(Guid workerId) {
        lock (_registration) {
            if (!IsRegistered || WorkerId != workerId) return false;

            IsRegistered = false;
            return true;
        }
    }

    /// <summary>
    /// Renews the lease and clears a mark: <see langword="false"/> when the row is gone, because a sweep took the worker's
    /// jobs. Answers the worker it renewed, which may no longer be the current one when the answer comes, and the jobs of
    /// that worker that someone asked to stop.
    /// </summary>
    public async Task<(Guid WorkerId, bool Renewed, List<Guid> CancelRequests)> RenewAsync(JobTimings timings,
        CancellationToken ct) {
        var workerId = WorkerId;
        var stamp = Stopwatch.GetTimestamp();
        await using var scope = Scopes.CreateAsyncScope();
        try {
            var session = scope.ServiceProvider.GetRequiredService<ISqlSession>();
            var renewed = await session.ExecuteAsync(
                    $"""
                     UPDATE {Tables.Workers}
                     SET lease_until = {JobStatements.LeaseClock(Provider, timings.LeaseDuration)}, suspected_on = NULL
                     WHERE id = {workerId}
                     """,
                    ct)
                .ConfigureAwait(false);
            if (renewed == 0) return (workerId, false, []);

            Renewed(workerId, stamp);
            var cancels = await CancelRequestsAsync(session, workerId, ct).ConfigureAwait(false);
            return (workerId, true, cancels);
        }
        catch (Exception ex) when (Provider == StoreProvider.Sqlite && JobStatements.IsSqliteBusy(ex,
                                       scope.ServiceProvider.GetServices<IConcurrencyFailureClassifier>().ToArray())) {
            // Busy: another transaction holds the write lock, so no sweep can take the jobs either (FR-036).
            Renewed(workerId, stamp);
            throw;
        }
        catch {
            lock (_registration)
                if (WorkerId == workerId)
                    _renewalFailed = true;
            throw;
        }
    }

    // Spec 0104, FR-010: a claim looks past the jobs of a role this node does not hold, as more of a WHERE on j. The roles
    // are read for each statement; one lost after the claim is seen before the job starts (JobWorker).
    private SqlStatement RoleIsHeld() {
        return roles?.Held() is { Count: > 0 } held
            ? new SqlStatement($" AND (j.role IS NULL OR j.role IN {held})")
            : SqlStatement.Verbatim(" AND j.role IS NULL");
    }

    // The queue of the row a statement of this class names j.
    private static readonly SqlStatement QueueColumn = SqlStatement.Verbatim("j.queue");

    /// <summary>
    /// The read of a poll (ADR-0221): one statement outside a write transaction that says what a claim has to do.
    /// <see cref="ClaimReasons.Due"/> for a due waiting job of a known name, in a queue that has room on this node and is
    /// neither paused (spec 0082) nor held (spec 0092), whose key does not run and whose role this node holds (spec 0104); <see cref="ClaimReasons.Sweep"/> for a
    /// worker row whose lease expired or that is suspected, this worker's own included, and for a running job of a known
    /// name whose worker row is gone; <see cref="ClaimReasons.Unowned"/> for a running job of this worker that none of its
    /// runs owns; <see cref="ClaimReasons.Cancels"/> for one that someone asked to stop.
    /// It is a hint only: the claim decides again under its lock, and nothing of exclusion or limits rests on it. A claim
    /// leaves out the statements of a reason that did not hold. What becomes true after the read is found by the next
    /// poll's, because every poll that claims on this hint made the read first, whatever load it is under.
    /// On PostgreSQL it also says which queues have a due job and whether the one due first has a key, from which the claim
    /// chooses how it takes its lock (ADR-0260).
    /// </summary>
    /// <param name="known">The names and former names this application knows.</param>
    /// <param name="queuesWithRoom">The queues in which this node may start a job now; empty when it may start none.</param>
    /// <param name="owned">The jobs this worker's runs own, taken before the read.</param>
    /// <param name="now">The application's clock, for due times.</param>
    /// <param name="ct">Cancels the read.</param>
    public async Task<PollRead> HasWorkAsync(IReadOnlyCollection<string> known, IReadOnlyCollection<string> queuesWithRoom,
        IReadOnlyCollection<Guid> owned, DateTimeOffset now, CancellationToken ct) {
        var started = queuesWithRoom.Where(queue => StartOf(queue) is not null).ToList();
        var read = await ReadWorkAsync(known, queuesWithRoom, owned, now, ct).ConfigureAwait(false);
        foreach (var due in read.Due)
            if (due.Keyed) _keyedQueues.Add(due.Queue);

        // Nothing is due from where the last claim found work on: what is due before that is looked for from the beginning,
        // at once when there is nothing else to do.
        var over = started.Where(queue => !read.Due.Any(due => due.Queue == queue)).ToList();
        foreach (var queue in over) _starts.Remove(queue);

        return over.Count > 0 && read.Due.Count == 0
            ? await ReadWorkAsync(known, queuesWithRoom, owned, now, ct).ConfigureAwait(false)
            : read;
    }

    private async Task<PollRead> ReadWorkAsync(IReadOnlyCollection<string> known, IReadOnlyCollection<string> queuesWithRoom,
        IReadOnlyCollection<Guid> owned, DateTimeOffset now, CancellationToken ct) {
        var workerId = WorkerId;
        await using var scope = Scopes.CreateAsyncScope();
        var session = scope.ServiceProvider.GetRequiredService<ISqlSession>();
        var clock = JobStatements.LeaseClock(Provider, TimeSpan.Zero);
        IReadOnlyCollection<Guid> runs = owned.Count > 0 ? owned : [Guid.Empty];
        var (anyDue, dueQueues) = DueReads(queuesWithRoom, known, now);
        var rows = await session.QueryAsync<PollRow>(
                $"""
                 SELECT
                   {(int)ClaimReasons.Due} * (SELECT count(*) FROM ({anyDue} LIMIT 1) due)
                 + {(int)ClaimReasons.Sweep} * (SELECT count(*) FROM (
                       SELECT 1 WHERE EXISTS (
                               SELECT 1 FROM {Tables.Workers} WHERE lease_until < {clock} OR suspected_on IS NOT NULL)
                         OR EXISTS (
                               SELECT 1 FROM {Tables.Jobs} o
                               WHERE o.state = {JobStates.Running} AND o.name IN {known}
                                 AND NOT EXISTS (SELECT 1 FROM {Tables.Workers} w WHERE w.id = o.worker_id))) sweep)
                 + {(int)ClaimReasons.Unowned} * (SELECT count(*) FROM (
                       SELECT 1 FROM {Tables.Jobs} m
                       WHERE m.worker_id = {workerId} AND m.state = {JobStates.Running} AND m.id NOT IN {runs}
                       LIMIT 1) unowned)
                 + {(int)ClaimReasons.Cancels} * (SELECT count(*) FROM (
                       SELECT 1 FROM {Tables.Jobs} c
                       WHERE c.worker_id = {workerId} AND c.state = {JobStates.Running} AND c.cancel_requested = {true}
                       LIMIT 1) cancels) AS reasons,
                   CAST(NULL AS text) AS queue, {false} AS keyed{dueQueues}
                 """,
                ct)
            .ConfigureAwait(false);
        // One row without a queue, and one per queue with a due job.
        var reasons = ClaimReasons.None;
        var due = new List<DueQueue>();
        foreach (var row in rows) {
            reasons |= (ClaimReasons)row.Reasons;
            if (row.Queue is { } queue) due.Add(new DueQueue(queue, row.Keyed));
        }

        return new PollRead(reasons, due);
    }

    // The due jobs of the read, in the form each database reads them best.
    //
    // On PostgreSQL a row per queue with a due job, from a read of its own per queue, which walks the index over the
    // waiting jobs from the job due first and stops at the first that may start. One read over all queues cannot do that:
    // the queue is a column there, so the pauses and the holds become anti-joins, for which the planner expects one row to
    // be left, and it charges a LIMIT 1 for a scan of every waiting job. That estimate passes jit_above_cost at some
    // 12,000 waiting jobs, and PostgreSQL then compiles the statement at every poll, for 30 to 250 ms. With the queue as a
    // value both are looked up once, and the estimate does not depend on the backlog.
    //
    // On SQLite one read over all queues, and only whether it finds a job: its claims have one form.
    private (SqlStatement AnyDue, SqlStatement DueQueues) DueReads(IReadOnlyCollection<string> queues,
        IReadOnlyCollection<string> known, DateTimeOffset now) {
        var mayRun = RoleIsHeld();
        // An empty list binds no IN list, and there is nothing to look for.
        var none = SqlStatement.Verbatim("SELECT 1 WHERE 1 = 0");
        if (queues.Count == 0) return (none, SqlStatement.Empty);
        if (Provider != StoreProvider.PostgreSql)
            return (new SqlStatement($"SELECT 1 {DueIn(new SqlStatement($"j.queue IN {queues}"), QueueColumn)}"),
                SqlStatement.Empty);

        var due = SqlStatement.Empty;
        foreach (var queue in queues) {
            var name = new SqlStatement($"{queue}");
            due = new SqlStatement(
                $"""
                 {due}
                 UNION ALL SELECT {(int)ClaimReasons.Due}, {name}, next.keyed FROM (
                     SELECT j.job_key IS NOT NULL AS keyed
                     {DueIn(new SqlStatement($"j.queue = {name}{From(queue)}"), name)}
                     ORDER BY j.due_on_utc, j.id
                     LIMIT 1) next
                 """);
        }

        return (none, due);

        SqlStatement DueIn(SqlStatement inQueue, SqlStatement queue) {
            return new SqlStatement(
                $"""
                 FROM {Tables.Jobs} j
                 WHERE j.state = {JobStates.Waiting} AND {inQueue} AND j.due_on_utc <= {now} AND j.name IN {known}
                   {Tables.QueueIsOpen(queue, now)}{mayRun}
                   AND (j.job_key IS NULL OR NOT EXISTS (
                       SELECT 1 FROM {Tables.Jobs} r WHERE r.state = {JobStates.Running} AND r.job_key = j.job_key))
                 """);
        }
    }

    // Where the last shared claim of a queue found work (ADR-0260). While a transaction is open anywhere in the database,
    // PostgreSQL keeps the index entries of every job started since, and a look from the beginning walks over all of them
    // each time. So a look starts at the job due first in the last claim, and once in a while from the beginning, for a job
    // whose enqueue committed late or whose claim rolled back. Never in a queue with job keys: a job passed over because its
    // key ran is due earlier than the jobs taken after it.
    private readonly record struct QueueStart(DateTimeOffset DueOnUtc, long FromTheBeginning);

    /// <summary>How long looks of a queue start where its last claim found work before one starts from the beginning.</summary>
    internal static readonly TimeSpan LookFromTheBeginning = TimeSpan.FromSeconds(1);

    private DateTimeOffset? StartOf(string queue) {
        return _starts.TryGetValue(queue, out var start)
               && Stopwatch.GetElapsedTime(start.FromTheBeginning) < LookFromTheBeginning
            ? start.DueOnUtc
            : null;
    }

    private SqlStatement From(string queue) {
        return StartOf(queue) is { } from ? new SqlStatement($" AND j.due_on_utc >= {from}") : SqlStatement.Empty;
    }

    // Once a shared claim committed: the next look of the queue starts at the job due first in it, unless the claim ran out
    // of due jobs, since then only a look from the beginning can find more.
    private void KeepStart(string queue, DateTimeOffset? from, IEnumerable<JobRow> started, bool ranOut, JobCatalog catalog) {
        var first = started.Where(job => job.Queue == queue).Select(static job => (DateTimeOffset?)job.DueOnUtc).Min();
        if (ranOut || first is not { } due || _keyedQueues.Contains(queue)
            || catalog.All.Any(job => job.Key is not null && (job.Queue == queue || job.OtherQueues.Contains(queue)))) {
            _starts.Remove(queue);
            return;
        }

        _starts[queue] = new QueueStart(due, from is null ? Stopwatch.GetTimestamp() : _starts[queue].FromTheBeginning);
    }

    /// <summary>The jobs of this worker that someone asked to stop, read outside a write transaction.</summary>
    public async Task<List<Guid>> ReadCancelRequestsAsync(CancellationToken ct) {
        await using var scope = Scopes.CreateAsyncScope();
        return await CancelRequestsAsync(scope.ServiceProvider.GetRequiredService<ISqlSession>(), WorkerId, ct)
            .ConfigureAwait(false);
    }

    private async Task<List<Guid>> CancelRequestsAsync(ISqlStatementSession session, Guid workerId,
        CancellationToken ct) {
        return await session.QueryValuesAsync<Guid>(
                $"""
                 SELECT id FROM {Tables.Jobs}
                 WHERE worker_id = {workerId} AND state = {JobStates.Running} AND cancel_requested = {true}
                 """,
                ct)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// One claim (FR-018 to FR-020, FR-024, FR-025, FR-033): under the claim's lock (PostgreSQL's advisory transaction
    /// lock, SQLite's write lock), renew this worker's lease, move the running jobs of this worker that none of its runs
    /// owns and sweep, each only if <paramref name="reasons"/> names it, then give each free place to the queue whose turn
    /// it is (specs 0084 and 0093) and take there, unless it is paused, the due jobs of known names whose key does not run,
    /// one per key, in the order of their due times.
    /// </summary>
    /// <remarks>
    /// A running job of this worker without a run is one whose end could not be written while the database was away, or
    /// one of a claim whose commit arrived and whose answer was lost: no sweep looks at the jobs of a live worker, so the
    /// worker moves them itself, by the rules of a lost run. <paramref name="owned"/> is taken before the claim, and that
    /// is free of races: the claims of a store follow one another, a claim's jobs are among the runs before the next
    /// claim, and a run leaves them only after its end was written or given up.
    /// </remarks>
    /// <param name="known">The names and former names this application knows.</param>
    /// <param name="owned">The jobs this worker's runs own, taken before the claim.</param>
    /// <param name="catalog">The jobs, for the rules a sweep moves a lost job by.</param>
    /// <param name="room">
    /// Answers what this node may start now, given every limit of the node. Asked once the claim holds its lock: runs that
    /// end while the claim waits for the claims of other nodes leave places it can fill, so a claim under contention takes
    /// more jobs, and the store needs fewer claims for them.
    /// </param>
    /// <param name="acrossNodes">The limit across nodes of a queue, or <see langword="null"/>.</param>
    /// <param name="time">The application's clock, for due times.</param>
    /// <param name="random">The jitter.</param>
    /// <param name="json">The canonical options, for a merge of a lost job.</param>
    /// <param name="timings">The lease timings.</param>
    /// <param name="schedules">
    /// The schedules whose times the claim handles before it looks for due jobs (spec 0069), with the names this node
    /// knows; <see langword="null"/> for a claim in which no time is due, which then sends no statement more.
    /// </param>
    /// <param name="ct">Cancels the claim.</param>
    /// <param name="reasons">
    /// What <see cref="HasWorkAsync"/> found for this claim. Every reason for a claim made without that read, which then
    /// does everything.
    /// </param>
    /// <param name="due">
    /// The queues that read found a due job in, on PostgreSQL. A claim for them alone shares its lock with the claims of
    /// other nodes when none of them needs a check across nodes (<see cref="MayShare"/>).
    /// </param>
    /// <returns>The claimed jobs, the moves the sweep made, and whether the worker is still registered.</returns>
    public async Task<ClaimResult> ClaimAsync(
        IReadOnlyCollection<string> known,
        IReadOnlyCollection<Guid> owned,
        JobCatalog catalog,
        Func<NodeRoom> room,
        Func<string, int?> acrossNodes,
        TimeProvider time,
        Func<double> random,
        JsonSerializerOptions json,
        JobTimings timings,
        ScheduleClaim? schedules,
        CancellationToken ct,
        ClaimReasons reasons = ClaimReasons.All,
        IReadOnlyList<DueQueue>? due = null) {
        var workerId = WorkerId;
        var stamp = Stopwatch.GetTimestamp();
        var shared = schedules is null && MayShare(reasons, due, acrossNodes) ? due : null;
        await using var scope = Scopes.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<ISqlDatabase>();
        if (shared is [var only] && reasons == ClaimReasons.Due)
            return await ClaimQueueAsync(database, only.Queue, known, catalog, room, time, timings, stamp, ct)
                .ConfigureAwait(false);

        await using var tx = await database.BeginTransactionAsync(ct).ConfigureAwait(false);
        var renewed = await tx.ExecuteAsync(LockAndRenew(workerId, timings, shared is not null), ct).ConfigureAwait(false);
        if (renewed == 0) {
            await tx.CommitAsync(CancellationToken.None).ConfigureAwait(false);
            return new ClaimResult { WorkerId = workerId, Registered = false };
        }

        // The application's clock once the claim holds its lock: a job that ended before is seen as ended, and starts
        // no earlier than that.
        var now = time.GetUtcNow();
        var unowned = !reasons.HasFlag(ClaimReasons.Unowned)
            ? []
            : await tx.QueryAsync<JobRow>(
                    $"""
                     SELECT {JobStatements.Columns} FROM {Tables.Jobs}
                     WHERE worker_id = {workerId} AND state = {JobStates.Running}
                     """,
                    ct)
                .ConfigureAwait(false);
        unowned.RemoveAll(job => owned.Contains(job.Id));
        var unmovable = new List<(Guid JobId, string Name, Exception Error)>();
        // The ends the moves wrote, for the metrics once the claim committed; only while someone records them.
        // And for their client events (spec 0082, FR-028).
        var written = JobTelemetry.Ended.Enabled || Changes is not null ? new List<(JobRow Job, string State)>() : null;
        var waits = Provider == StoreProvider.PostgreSql ? new MoveWaits(tx) : null;
        var apart = new List<(JobRow Job, JobNext Next)>();
        var unownedHeld = await MoveAsync(tx, unowned, catalog, now, random, json, unmovable, written, apart, waits, ct)
            .ConfigureAwait(false);
        var (moved, lostHeld) = !reasons.HasFlag(ClaimReasons.Sweep)
            ? (0, 0)
            : await SweepAsync(tx, known, catalog, workerId, now, random, json, timings, unmovable, written, apart, waits, ct)
                .ConfigureAwait(false);
        // Before the due jobs are looked for, so a job a schedule enqueues starts in this claim.
        var scheduled = schedules is { Schedules.Count: > 0 }
            ? await ScheduleStep.RunAsync(tx, Provider, Tables, Key, schedules.Schedules, schedules.Knows, json, now, waits, ct)
                .ConfigureAwait(false)
            : null;

        var free = room();
        var turns = _shares.Begin(free.Queues);
        var read = new Dictionary<string, DueJobs>(StringComparer.Ordinal);
        var claimed = await StartDueAsync(tx, turns, free, acrossNodes, known, shared, read, workerId, now, ct)
            .ConfigureAwait(false);

        var cancels = reasons.HasFlag(ClaimReasons.Cancels)
            ? await CancelRequestsAsync(tx, workerId, ct).ConfigureAwait(false)
            : [];
        // Without the stopping token: a claim that commits must answer its jobs, so the shutdown waits for them or lets
        // them go; one cancelled during its commit could have taken jobs that no run owns.
        await tx.CommitAsync(CancellationToken.None).ConfigureAwait(false);
        if (shared is not null)
            foreach (var (queue, jobs) in read)
                KeepStart(queue, jobs.From, claimed, jobs.RanOut, catalog);
        Committed(workerId, stamp, turns, claimed, written, scheduled, catalog, now);
        return new ClaimResult {
            WorkerId = workerId, Registered = true, Claimed = claimed, Moved = moved,
            Unowned = unowned.Count - unownedHeld, Held = unownedHeld + lostHeld, CancelRequests = cancels,
            Unmovable = unmovable, Schedules = scheduled, EndApart = apart
        };
    }

    /// <summary>
    /// Whether a claim may take its lock shared (ADR-0260): it has nothing to do but to start due jobs, and the queues they
    /// wait in have no limit across nodes and a job without a key due first. Such claims run side by side, and
    /// <c>FOR UPDATE SKIP LOCKED</c> gives them different jobs. What has to be alone takes the lock exclusively: a job with a
    /// key and a limit across nodes, which are checked against what every node runs, the moves of lost runs and the
    /// schedules; a pause and a hold do too, so no claim that began before one starts a job of its queue after it.
    /// </summary>
    /// <remarks>
    /// A shared claim starts no job with a key. It passes over one that is due, which the next read of a poll then finds
    /// first in its queue, so that claim takes the lock exclusively and starts it.
    /// </remarks>
    private bool MayShare(ClaimReasons reasons, IReadOnlyList<DueQueue>? due, Func<string, int?> acrossNodes) {
        return Provider == StoreProvider.PostgreSql && due is { Count: > 0 }
               && (reasons & ~(ClaimReasons.Due | ClaimReasons.Cancels)) == ClaimReasons.None
               && due.All(queue => !queue.Keyed && acrossNodes(queue.Queue) is null);
    }

    // The claim holds the lock, so its own worker is alive: it renews here too, which on SQLite is the renewal that
    // got past a long transaction first. On PostgreSQL the renewal's statement takes the lock, which saves the claims
    // of every node a round trip: the lease clock is read once the lock is held, since it is computed from the joined
    // row; a worker row that is gone ends the claim, whether the lock was taken or not; and every later statement takes
    // a snapshot of its own (read committed), so it sees what the claims before this one committed.
    private SqlStatement LockAndRenew(Guid workerId, JobTimings timings, bool shared) {
        var (takeLock, fromLock) = Provider == StoreProvider.PostgreSql
            ? (new SqlStatement(
                    $"WITH claim AS MATERIALIZED (SELECT {LockFunction(shared)}(hashtextextended({Tables.ClaimLock}, 0))) "),
                SqlStatement.Verbatim("FROM claim "))
            : (SqlStatement.Empty, SqlStatement.Empty);
        return new SqlStatement(
            $"""
             {takeLock}UPDATE {Tables.Workers}
             SET lease_until = {JobStatements.LeaseClock(Provider, timings.LeaseDuration)}, suspected_on = NULL
             {fromLock}WHERE id = {workerId}
             """);
    }

    private static SqlStatement LockFunction(bool shared) {
        return shared
            ? SqlStatement.Verbatim("pg_advisory_xact_lock_shared")
            : SqlStatement.Verbatim("pg_advisory_xact_lock");
    }

    /// <summary>
    /// The shared claim of the one queue that has due jobs, in one round trip (ADR-0260): the lock with the renewal, the
    /// jobs, and the commit.
    /// </summary>
    /// <remarks>
    /// The transaction is the batch's own text, since a driver's commit is a round trip more, and names its isolation
    /// level as the driver's would: under read committed each statement has a snapshot of its own, so the look for jobs
    /// sees every pause and hold that committed before the claim got its lock. The room is counted before the lock is held;
    /// a shared claim hardly waits for it.
    /// </remarks>
    private async Task<ClaimResult> ClaimQueueAsync(ISqlDatabase database, string queue, IReadOnlyCollection<string> known,
        JobCatalog catalog, Func<NodeRoom> room, TimeProvider time, JobTimings timings, long stamp, CancellationToken ct) {
        var workerId = WorkerId;
        await using var session = await database.OpenSessionAsync(ct).ConfigureAwait(false);
        var connection = await session.GetConnectionAsync(ct).ConfigureAwait(false);
        var free = room();
        var turns = _shares.Begin(free.Queues);
        var limit = free.RoomOf(queue);
        var from = StartOf(queue);
        var now = time.GetUtcNow();
        await using var batch = connection.CreateBatchToRun(
            SqlStatement.Verbatim("BEGIN ISOLATION LEVEL READ COMMITTED"),
            new SqlStatement($"{LockAndRenew(workerId, timings, shared: true)} RETURNING id"),
            // The ids as an array: a join could make the planner read the whole table for a few rows.
            new SqlStatement(
                $"""
                 UPDATE {Tables.Jobs}
                 {Started(workerId, now)}
                 WHERE id = ANY(ARRAY(
                         SELECT j.id FROM {Tables.Jobs} j
                         WHERE j.state = {JobStates.Waiting} AND j.queue = {queue}{From(queue)} AND j.due_on_utc <= {now}
                           AND j.name IN {known}
                           {Tables.QueueIsOpen(new SqlStatement($"{queue}"), now)}{RoleIsHeld()}
                           AND j.job_key IS NULL
                         ORDER BY j.due_on_utc, j.id
                         LIMIT {limit}{JobStatements.ForUpdate(Provider, skipLocked: true)}))
                   AND EXISTS (SELECT 1 FROM {Tables.Workers} w WHERE w.id = {workerId})
                 RETURNING {JobStatements.Columns}
                 """),
            SqlStatement.Verbatim("COMMIT"));
        // Without the stopping token from here on, as a claim's commit: the batch commits on the server, and one cancelled
        // on its way could have taken jobs that no run owns.
        ct.ThrowIfCancellationRequested();
        bool renewed;
        List<JobRow> claimed;
        await using (var reader = await batch.ExecuteReaderAsync(CancellationToken.None).ConfigureAwait(false)) {
            renewed = await reader.ReadAsync(CancellationToken.None).ConfigureAwait(false);
            await reader.NextResultAsync(CancellationToken.None).ConfigureAwait(false);
            claimed = await JobRow.SqlMapper.ReadAllAsync(reader, CancellationToken.None).ConfigureAwait(false);
            // To the end, so an error of the commit is thrown here.
            while (await reader.NextResultAsync(CancellationToken.None).ConfigureAwait(false)) { }
        }

        if (!renewed) return new ClaimResult { WorkerId = workerId, Registered = false };

        // RETURNING keeps no order.
        claimed.Sort(static (left, right) => left.DueOnUtc.CompareTo(right.DueOnUtc) is not 0 and var byDue
            ? byDue
            : left.Id.CompareTo(right.Id));
        // The turns as a claim over all queues would have given them: the others have no due job.
        for (var taken = 0; taken < free.Places && turns.Next() is { } next;) {
            if (next.Queue == queue && taken < claimed.Count) {
                turns.Started(queue);
                taken++;
            }
            else {
                turns.PassOver(next.Queue);
            }
        }

        KeepStart(queue, from, claimed, ranOut: claimed.Count < limit, catalog);
        Committed(workerId, stamp, turns, claimed, null, null, catalog, now);
        return new ClaimResult { WorkerId = workerId, Registered = true, Claimed = claimed };
    }

    // What a claim does once it committed: one that rolled back started, ended and told nothing.
    private void Committed(Guid workerId, long stamp, QueueShares.Turns turns, IReadOnlyList<JobRow> claimed,
        List<(JobRow Job, string State)>? written, ScheduleStepResult? scheduled, JobCatalog catalog, DateTimeOffset now) {
        _shares.Keep(turns);
        if (JobTelemetry.Started.Enabled || JobTelemetry.StartDelay.Enabled)
            foreach (var job in claimed)
                JobTelemetry.RecordStarted(JobTelemetry.NameOf(catalog, job.Name), job.Queue, now - job.DueOnUtc);
        if (written is not null && JobTelemetry.Ended.Enabled)
            foreach (var (job, state) in written)
                JobTelemetry.RecordWritten(JobTelemetry.NameOf(catalog, job.Name), job.Queue, state, failedAttempt: false);
        // Spec 0082, FR-028: the jobs this claim started, moved and enqueued.
        if (Changes is { } changes) {
            foreach (var job in claimed) changes.Changed(JobChange.Of(job, Key));
            foreach (var (job, state) in written ?? [])
                changes.Changed(JobChange.Ended(job, state, Key, now, catalog.TryGetByName(job.Name, out var descriptor)
                    ? descriptor.Name
                    : job.Name, null));
            if (scheduled is not null)
                foreach (var change in scheduled.Changes)
                    changes.Changed(change);
        }

        Renewed(workerId, stamp);
        lock (_registration)
            if (WorkerId == workerId)
                LeaseLapsed = false;
    }

    // What the start of a job writes to its row.
    private static SqlStatement Started(Guid workerId, DateTimeOffset now) {
        return new SqlStatement(
            $"""
             SET state = {JobStates.Running}, worker_id = {workerId}, attempt = attempt + 1, started_on_utc = {now},
                 cancel_requested = {false}, postponed = {false}
             """);
    }

    // Gives the free places one by one to the queue whose turn it is, and starts the jobs they get in one statement. A
    // queue is read at its first turn, once: the read answers enough candidates for every place that is left, so its later
    // turns ask nothing, and a queue whose turn does not come is not read (spec 0093, FR-018). A shared claim passes over the
    // queues its poll's read found no due job in: one of them could need the lock alone.
    private async Task<List<JobRow>> StartDueAsync(
        ISqlTransaction tx, QueueShares.Turns turns, NodeRoom free, Func<string, int?> acrossNodes,
        IReadOnlyCollection<string> known, IReadOnlyList<DueQueue>? shared, Dictionary<string, DueJobs> due, Guid workerId,
        DateTimeOffset now, CancellationToken ct) {
        // Across the queues: two jobs of one key may wait in two of them, and nothing here is written before the end.
        var keys = new HashSet<string>(StringComparer.Ordinal);
        var ids = new List<Guid>();
        while (ids.Count < free.Places && turns.Next() is { } next) {
            if (shared is not null && !shared.Any(queue => queue.Queue == next.Queue)) {
                turns.PassOver(next.Queue);
                continue;
            }

            if (!due.TryGetValue(next.Queue, out var jobs))
                due[next.Queue] = jobs = await ReadDueAsync(tx, next.Queue, Math.Min(next.Room, free.Places - ids.Count),
                        acrossNodes, known, keys, shared is not null, now, ct)
                    .ConfigureAwait(false);

            if (jobs.Next(keys) is { } id) {
                ids.Add(id);
                turns.Started(next.Queue);
            }
            else {
                turns.PassOver(next.Queue);
            }
        }

        // The deliveries of events, in places of their own.
        if (free.Events is { Room: > 0 } events && (shared is null || shared.Any(queue => queue.Queue == events.Queue))) {
            var jobs = await ReadDueAsync(tx, events.Queue, events.Room, acrossNodes, known, keys, shared is not null, now, ct)
                .ConfigureAwait(false);
            due[events.Queue] = jobs;
            while (jobs.Next(keys) is { } id) ids.Add(id);
        }

        if (ids.Count == 0) return [];

        var started = await tx.QueryAsync<JobRow>(
                $"""
                 UPDATE {Tables.Jobs}
                 {Started(workerId, now)}
                 WHERE id IN {ids} AND state = {JobStates.Waiting}
                 RETURNING {JobStatements.Columns}
                 """,
                ct)
            .ConfigureAwait(false);
        // RETURNING keeps no order; start in the order of the turns.
        started.Sort((left, right) => ids.IndexOf(left.Id).CompareTo(ids.IndexOf(right.Id)));
        return started;
    }

    private async Task<DueJobs> ReadDueAsync(ISqlTransaction tx, string queue, int room, Func<string, int?> acrossNodes,
        IReadOnlyCollection<string> known, IReadOnlyCollection<string> taken, bool shared, DateTimeOffset now,
        CancellationToken ct) {
        if (room <= 0) return DueJobs.None;

        if (acrossNodes(queue) is { } across) {
            var running = await tx.QueryValueAsync<long>(
                    $"SELECT count(*) FROM {Tables.Jobs} WHERE state = {JobStates.Running} AND queue = {queue}", ct)
                .ConfigureAwait(false);
            room = (int)Math.Min(room, across - running);
            if (room <= 0) return DueJobs.None;
        }

        // More candidates than room, since jobs of one key take one place between them. A paused queue (spec 0082) and a
        // held one (spec 0092) answer none: both are read in this statement, by the primary keys of tables that are empty
        // on almost every host, so they cost the claim no round trip, and they are exact, since a pause and a hold take
        // the claim's lock to commit.
        // A shared claim starts no job with a key, so it needs none.
        var limit = shared ? room : Math.Min(room * 4, 400);
        var from = shared ? StartOf(queue) : null;
        // The jobs of the keys this claim took from other queues run only once it writes its starts. Without this the
        // candidates could all be of such a key, and a place would stay empty although a later job of the queue may start.
        var notTaken = taken.Count == 0 ? SqlStatement.Empty : new SqlStatement($"j.job_key NOT IN {taken} AND ");
        var mayStart = shared
            ? SqlStatement.Verbatim("j.job_key IS NULL")
            : new SqlStatement(
                $"""
                 (j.job_key IS NULL OR {notTaken}NOT EXISTS (
                       SELECT 1 FROM {Tables.Jobs} r WHERE r.state = {JobStates.Running} AND r.job_key = j.job_key))
                 """);
        var candidates = await tx.QueryAsync<JobCandidate>(
                $"""
                 SELECT j.id, j.job_key FROM {Tables.Jobs} j
                 WHERE j.state = {JobStates.Waiting} AND j.queue = {queue}{(shared ? From(queue) : SqlStatement.Empty)}
                   AND j.due_on_utc <= {now} AND j.name IN {known}
                   {Tables.QueueIsOpen(new SqlStatement($"{queue}"), now)}{RoleIsHeld()}
                   AND {mayStart}
                 ORDER BY j.due_on_utc, j.id
                 LIMIT {limit}{JobStatements.ForUpdate(Provider, skipLocked: true)}
                 """,
                ct)
            .ConfigureAwait(false);
        return new DueJobs(candidates, room, limit, from);
    }

    // The due jobs of one queue as the claim read them, in the order of their due times, and how many it may still start.
    private sealed class DueJobs(IReadOnlyList<JobCandidate> candidates, int room, int limit, DateTimeOffset? from) {
        public static DueJobs None => new([], 0, 0, null);

        // Where the read began, or null for the beginning.
        public DateTimeOffset? From => from;

        // Whether the claim took every due job the read could find.
        public bool RanOut => _next >= candidates.Count && candidates.Count < limit;

        private int _next;
        private int _room = room;

        // The next job whose key no job of this claim took, or null when the queue can start no more.
        public Guid? Next(HashSet<string> keys) {
            while (_room > 0 && _next < candidates.Count) {
                var candidate = candidates[_next++];
                if (candidate.JobKey is { } key && !keys.Add(key)) continue;

                _room--;
                return candidate.Id;
            }

            return null;
        }
    }

    // The two steps of a takeover, then the jobs without a worker that this application knows, each by its rules.
    // Answers how many it moved and how many an application's open transaction held for the next claim.
    private async Task<(int Moved, int Held)> SweepAsync(
        ISqlTransaction tx, IReadOnlyCollection<string> known, JobCatalog catalog, Guid workerId, DateTimeOffset now,
        Func<double> random, JsonSerializerOptions json, JobTimings timings,
        List<(Guid JobId, string Name, Exception Error)> unmovable, List<(JobRow Job, string State)>? written,
        List<(JobRow Job, JobNext Next)> apart, MoveWaits? waits, CancellationToken ct) {
        await tx.ExecuteAsync(
                $"""
                 DELETE FROM {Tables.Workers}
                 WHERE id <> {workerId} AND suspected_on IS NOT NULL
                   AND suspected_on <= {JobStatements.LeaseClock(Provider, -timings.SuspectWait)}
                   AND lease_until < {JobStatements.LeaseClock(Provider, TimeSpan.Zero)}
                 """,
                ct)
            .ConfigureAwait(false);
        await tx.ExecuteAsync(
                $"""
                 UPDATE {Tables.Workers} SET suspected_on = {JobStatements.LeaseClock(Provider, TimeSpan.Zero)}
                 WHERE id <> {workerId} AND suspected_on IS NULL
                   AND lease_until < {JobStatements.LeaseClock(Provider, TimeSpan.Zero)}
                 """,
                ct)
            .ConfigureAwait(false);

        var lost = await tx.QueryAsync<JobRow>(
                $"""
                 SELECT {JobStatements.Columns} FROM {Tables.Jobs} j
                 WHERE j.state = {JobStates.Running} AND j.name IN {known}
                   AND NOT EXISTS (SELECT 1 FROM {Tables.Workers} w WHERE w.id = j.worker_id)
                 """,
                ct)
            .ConfigureAwait(false);
        var held = await MoveAsync(tx, lost, catalog, now, random, json, unmovable, written, apart, waits, ct)
            .ConfigureAwait(false);
        return (lost.Count - held, held);
    }

    // Each job by its rules, as a run that was lost: the fence is the worker the row names, so a job that another claim
    // moved meanwhile stays as it is. A job that cannot be merged ends as failed alone (JobRules). Any other failure but
    // the database's comes before the job's first write, so the job stays as it was and the claim goes on with the others
    // (FR-033); a statement the database refuses ends the claim, which the next poll makes again. On PostgreSQL each move
    // runs under a savepoint and waits for an application's open transaction a short time at most (MoveWaits): a job
    // held so stays as it was, for the next claim. Answers how many were held.
    private async Task<int> MoveAsync(
        ISqlTransaction tx, List<JobRow> jobs, JobCatalog catalog, DateTimeOffset now, Func<double> random,
        JsonSerializerOptions json, List<(Guid JobId, string Name, Exception Error)> unmovable,
        List<(JobRow Job, string State)>? written, List<(JobRow Job, JobNext Next)> apart, MoveWaits? waits,
        CancellationToken ct) {
        if (jobs.Count == 0) return 0;

        var held = 0;
        foreach (var job in jobs) {
            if (ends?.Tells(job.ParentId) == true && NextOf(job, out _) is { Waits: false } end) {
                apart.Add((job, end));
                continue;
            }

            if (waits is not null) await waits.BeginAsync(ct).ConfigureAwait(false);
            string? state;
            try {
                var next = NextOf(job, out var descriptor);
                state = await JobRules.EndAsync(tx, Provider, Tables, job, job.WorkerId ?? Guid.Empty, next, descriptor, json, now,
                        ct)
                    .ConfigureAwait(false);
            }
            catch (Exception ex) when (waits is not null && JobStatements.IsLockTimeout(ex)) {
                // Held, not failed: no error, and not unmovable. The next claim tries again.
                await waits.UndoAsync().ConfigureAwait(false);
                held++;
                continue;
            }
            catch (Exception ex) when (ex is not (DbException or OperationCanceledException)) {
                if (waits is not null) await waits.UndoAsync().ConfigureAwait(false);
                unmovable.Add((job.Id, job.Name, ex));
                continue;
            }

            if (waits is not null) await waits.EndAsync(ct).ConfigureAwait(false);
            if (state is not null) written?.Add((job, state));
        }

        if (waits is not null) await waits.RestoreAsync(ct).ConfigureAwait(false);
        return held;

        JobNext NextOf(JobRow job, out JobDescriptor? descriptor) {
            catalog.TryGetByName(job.Name, out descriptor);
            return JobOutcomes.Next(job.CancelRequested ? RunEnd.Cancelled : RunEnd.Lost, null, job.Failures, job.Losses,
                JobRetryPolicy.Default, descriptor?.OnInterrupted ?? OnInterrupted.Retry, now, random);
        }
    }

    /// <summary>
    /// How long the moves of one claim on PostgreSQL wait for a lock that an application's open transaction holds: the
    /// newer waiting job's row, which an enqueue under <c>Keep</c>, <c>Replace</c> or <c>Merge</c> changed; the place of
    /// the one waiting job in the unique index, which an enqueue took; the job's own row, which a cancel changed. The
    /// claim holds the lock that the claims of every node wait for, so a wait without a limit there stops every node.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Each move runs under a savepoint with <c>SET LOCAL lock_timeout</c>; a lock it does not get in time (55P03) rolls
    /// the move back to its savepoint, so nothing of it is written, and leaves the job as it was for the next claim.
    /// <c>NOWAIT</c> or <c>SKIP LOCKED</c> would not do: neither applies to the wait in the unique index or to an
    /// <c>UPDATE</c>, and a row skipped as locked would read as "no newer job waits". A wait is limited to
    /// <see cref="PerWait"/>, and the waits of a claim to <see cref="InAll"/> together: once that is spent, each further
    /// wait gets one millisecond, so a job that is not held still moves and one that is costs a round trip.
    /// </para>
    /// <para>
    /// Both limits are short on purpose. While the application's transaction stays open, every poll of every node finds
    /// the held job again and pays the wait once more under the lock that all nodes queue for: with ten nodes polling
    /// once a second, a wait of 100 ms per held job would keep that lock taken all the time. A job held now loses nothing
    /// by waiting for the next poll.
    /// </para>
    /// <para>
    /// The timeout applies to the moves only. The claim's own wait for its lock comes before it, and the transaction's
    /// previous <c>lock_timeout</c> is set back after the moves, before any other statement of the claim. SQLite needs
    /// none of this: the claim holds its one write lock, so no other transaction has a write open beside it.
    /// </para>
    /// </remarks>
    internal sealed class MoveWaits(ISqlTransaction tx) {
        /// <summary>The longest a move waits for one lock.</summary>
        public static readonly TimeSpan PerWait = TimeSpan.FromMilliseconds(20);

        /// <summary>The longest the moves of one claim wait in all, before each further wait gets one millisecond.</summary>
        public static readonly TimeSpan InAll = TimeSpan.FromMilliseconds(100);

        private const string Savepoint = "elarion_jobs_move";
        private long _started;
        private string? _previous;
        private int _applied;

        /// <summary>Sets the timeout this move may wait, and the savepoint it rolls back to when it was held.</summary>
        public async Task BeginAsync(CancellationToken ct) {
            if (_started == 0) _started = Stopwatch.GetTimestamp();

            _previous ??= await tx.QueryValueAsync<string>($"SELECT current_setting('lock_timeout')", ct)
                .ConfigureAwait(false);
            var left = InAll - Stopwatch.GetElapsedTime(_started);
            var milliseconds = (int)Math.Clamp(left.TotalMilliseconds, 1, PerWait.TotalMilliseconds);
            // Outside the savepoint, so a move rolled back does not take the setting with it; set only when it changes.
            if (milliseconds != _applied) {
                await tx.QueryValueAsync<string>(
                        $"SELECT set_config('lock_timeout', {milliseconds.ToString(CultureInfo.InvariantCulture)}, true)",
                        ct)
                    .ConfigureAwait(false);
                _applied = milliseconds;
            }

            await tx.CurrentTransaction!.SaveAsync(Savepoint, ct).ConfigureAwait(false);
        }

        /// <summary>Keeps what the move wrote.</summary>
        public async Task EndAsync(CancellationToken ct) {
            await tx.CurrentTransaction!.ReleaseAsync(Savepoint, ct).ConfigureAwait(false);
        }

        /// <summary>Takes back what the move wrote, and makes the transaction usable after the statement that failed.</summary>
        public async Task UndoAsync() {
            // Without the claim's token: a claim that goes on needs its transaction usable. Released after the rollback,
            // which leaves it defined, so the next move's savepoint does not nest inside it.
            var transaction = tx.CurrentTransaction!;
            await transaction.RollbackAsync(Savepoint, CancellationToken.None).ConfigureAwait(false);
            await transaction.ReleaseAsync(Savepoint, CancellationToken.None).ConfigureAwait(false);
        }

        /// <summary>Sets the transaction's previous <c>lock_timeout</c> back, for the statements of the claim that follow.</summary>
        public async Task RestoreAsync(CancellationToken ct) {
            if (_applied == 0) return;

            await tx.QueryValueAsync<string>($"SELECT set_config('lock_timeout', {_previous}, true)", ct)
                .ConfigureAwait(false);
            _applied = 0;
        }
    }

    /// <summary>
    /// The names of waiting jobs this application does not know that are overdue (FR-020). A job in a paused queue is not
    /// overdue work (spec 0082, FR-015): it waits because an operator paused its queue. Nor is one in a held queue (spec
    /// 0092, FR-021), whose service said that it is busy.
    /// </summary>
    public async Task<List<string>> UnknownOverdueAsync(IReadOnlyCollection<string> known, DateTimeOffset now,
        JobTimings timings, CancellationToken ct) {
        await using var scope = Scopes.CreateAsyncScope();
        var session = scope.ServiceProvider.GetRequiredService<ISqlSession>();
        var overdue = now - timings.Overdue;
        return await session.QueryValuesAsync<string>(
                $"""
                 SELECT DISTINCT j.name FROM {Tables.Jobs} j
                 WHERE j.state = {JobStates.Waiting} AND j.due_on_utc < {overdue} AND j.name NOT IN {known}
                   {Tables.QueueIsOpen(QueueColumn, now)}
                 ORDER BY j.name
                 LIMIT 20
                 """,
                ct)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// The queue and name of the waiting job of a known name that the claim would start next, in a queue that is neither
    /// paused nor held, and whose key does not run, read outside a write transaction; <see langword="null"/> when none is
    /// due. The
    /// test support's drain claims it next, so it runs the jobs as the claim orders them (spec 0084): the queue of the
    /// highest <paramref name="priority"/> that has a due job first, and inside it, and between queues of one priority,
    /// the job due first. Where the claim lets queues of one priority take turns, the drain takes the earlier due time,
    /// so what a test sees does not depend on the turn.
    /// </summary>
    /// <param name="known">The names and former names this application knows.</param>
    /// <param name="now">The application's clock.</param>
    /// <param name="priority">The priority of a queue, as the claim reads it.</param>
    /// <param name="ct">Cancels the read.</param>
    public async Task<(string Queue, string Name)?> NextDueAsync(IReadOnlyCollection<string> known, DateTimeOffset now,
        Func<string, int> priority, CancellationToken ct) {
        await using var scope = Scopes.CreateAsyncScope();
        var session = scope.ServiceProvider.GetRequiredService<ISqlSession>();
        // The first due job of each queue: a host has few queues, and the priorities are the options', not the store's.
        var firsts = await session.QueryAsync<JobQueueName>(
                $"""
                 SELECT d.queue, d.name, d.due_on_utc FROM (
                     SELECT j.queue, j.name, j.due_on_utc,
                            ROW_NUMBER() OVER (PARTITION BY j.queue ORDER BY j.due_on_utc, j.id) AS place
                     FROM {Tables.Jobs} j
                     WHERE j.state = {JobStates.Waiting} AND j.due_on_utc <= {now} AND j.name IN {known}
                       {Tables.QueueIsOpen(QueueColumn, now)}{RoleIsHeld()}
                       AND (j.job_key IS NULL OR NOT EXISTS (
                           SELECT 1 FROM {Tables.Jobs} r WHERE r.state = {JobStates.Running} AND r.job_key = j.job_key))
                 ) d
                 WHERE d.place = 1
                 """,
                ct)
            .ConfigureAwait(false);
        if (firsts.Count == 0) return null;

        var next = firsts
            .OrderByDescending(first => priority(first.Queue))
            .ThenBy(static first => first.DueOnUtc)
            .ThenBy(static first => first.Queue, StringComparer.Ordinal)
            .First();
        return (next.Queue, next.Name);
    }

    /// <summary>
    /// The waiting jobs by stored name, read outside a write transaction: what <see cref="JobTelemetry.Waiting"/>
    /// reports, counted only while a listener records it (FR-048).
    /// </summary>
    public async Task<List<JobNameCount>> CountWaitingAsync(CancellationToken ct) {
        await using var scope = Scopes.CreateAsyncScope();
        var session = scope.ServiceProvider.GetRequiredService<ISqlSession>();
        return await session.QueryAsync<JobNameCount>(
                $"SELECT name, count(*) AS waiting FROM {Tables.Jobs} WHERE state = {JobStates.Waiting} GROUP BY name",
                ct)
            .ConfigureAwait(false);
    }

    /// <summary>Deletes the worker's row when no job runs under it any more: a graceful shutdown.</summary>
    public async Task UnregisterAsync(CancellationToken ct) {
        if (!IsRegistered) return;

        await using var scope = Scopes.CreateAsyncScope();
        var session = scope.ServiceProvider.GetRequiredService<ISqlSession>();
        await session.ExecuteAsync(
                $"""
                 DELETE FROM {Tables.Workers}
                 WHERE id = {WorkerId} AND NOT EXISTS (
                     SELECT 1 FROM {Tables.Jobs} WHERE worker_id = {WorkerId} AND state = {JobStates.Running})
                 """,
                ct)
            .ConfigureAwait(false);
        IsRegistered = false;
    }

    /// <summary>The succeeded runs of each schedule the purge keeps, whatever the retention of other jobs (spec 0069, FR-021).</summary>
    public const int ScheduleRunsKept = 20;

    /// <summary>
    /// Deletes ended jobs past their retention (FR-044), in batches. The succeeded runs of a schedule follow a rule of
    /// their own: the last <see cref="ScheduleRunsKept"/> of each schedule stay, and older ones go, however young. The
    /// holds of queues whose time passed go too (spec 0092).
    /// </summary>
    public async Task<int> PurgeAsync(DateTimeOffset now, TimeSpan succeeded, TimeSpan failed, CancellationToken ct) {
        const int batch = 1_000;
        var shortBefore = now - succeeded;
        var longBefore = now - failed;
        string[] shortLived = [JobStates.Succeeded, JobStates.Cancelled, JobStates.Superseded];
        string[] longLived = [JobStates.Failed, JobStates.Interrupted];
        await using var scope = Scopes.CreateAsyncScope();
        var session = scope.ServiceProvider.GetRequiredService<ISqlSession>();
        var purged = 0;
        while (true) {
            var deleted = await session.ExecuteAsync(
                    $"""
                     DELETE FROM {Tables.Jobs} WHERE id IN (
                         SELECT id FROM {Tables.Jobs}
                         WHERE ended_on_utc IS NOT NULL
                           AND ((state IN {shortLived} AND ended_on_utc < {shortBefore}
                                 AND NOT (state = {JobStates.Succeeded} AND schedule_name IS NOT NULL))
                             OR (state IN {longLived} AND ended_on_utc < {longBefore}
                                 AND (order_no IS NULL OR order_no < 0)))
                         ORDER BY ended_on_utc
                         LIMIT {batch})
                     """,
                    ct)
                .ConfigureAwait(false);
            purged += deleted;
            if (deleted < batch) break;
        }

        purged += await session.ExecuteAsync(
                $"""
                 DELETE FROM {Tables.Jobs} WHERE id IN (
                     SELECT id FROM (
                         SELECT id, row_number() OVER (PARTITION BY schedule_name ORDER BY ended_on_utc DESC, id DESC) AS n
                         FROM {Tables.Jobs}
                         WHERE schedule_name IS NOT NULL AND state = {JobStates.Succeeded}) runs
                     WHERE n > {ScheduleRunsKept})
                 """,
                ct)
            .ConfigureAwait(false);
        // Spec 0092: a hold ends by its time, so its row is only left over.
        await session.ExecuteAsync($"DELETE FROM {Tables.QueueHolds} WHERE held_until < {now}", ct).ConfigureAwait(false);
        return purged;
    }
}

/// <summary>What a claim has to do, as the read of a poll found it (<see cref="JobStoreWorker.HasWorkAsync"/>).</summary>
[Flags]
internal enum ClaimReasons {
    /// <summary>Nothing: the poll makes no claim.</summary>
    None = 0,

    /// <summary>A job is due that this node has room for.</summary>
    Due = 1,

    /// <summary>A worker's lease expired or is suspected, or a running job has no worker any more.</summary>
    Sweep = 2,

    /// <summary>A job runs under this worker that none of its runs owns.</summary>
    Unowned = 4,

    /// <summary>Someone asked a job that runs under this worker to stop. No reason for a claim: a poll reads the requests alone.</summary>
    Cancels = 8,

    /// <summary>Everything: a claim made without the read.</summary>
    All = Due | Sweep | Unowned | Cancels
}

/// <summary>What the read of a poll found (<see cref="JobStoreWorker.HasWorkAsync"/>).</summary>
/// <param name="Reasons">What a claim has to do.</param>
/// <param name="Due">On PostgreSQL the queues with a due job; empty on SQLite, whose claims have one form.</param>
internal sealed record PollRead(ClaimReasons Reasons, IReadOnlyList<DueQueue> Due) {
    /// <summary>A claim made without the read.</summary>
    public static readonly PollRead Skipped = new(ClaimReasons.All, []);
}

/// <summary>A queue with a due job that may start.</summary>
/// <param name="Queue">The queue.</param>
/// <param name="Keyed">Whether the job due first has a key, so that only a claim that is alone may start it.</param>
internal readonly record struct DueQueue(string Queue, bool Keyed);

/// <summary>What one claim did.</summary>
internal sealed record ClaimResult {
    /// <summary>The worker the claim renewed: every answer of the claim is about it.</summary>
    public required Guid WorkerId { get; init; }

    /// <summary>Whether the worker's row was still there; <see langword="false"/> when a sweep gave it up.</summary>
    public required bool Registered { get; init; }

    public IReadOnlyList<JobRow> Claimed { get; init; } = [];

    /// <summary>How many jobs of lost workers the sweep moved.</summary>
    public int Moved { get; init; }

    /// <summary>How many running jobs of this worker the claim moved because none of its runs owned them.</summary>
    public int Unowned { get; init; }

    /// <summary>
    /// How many jobs the claim left to the next one because an application's open transaction held a lock their move
    /// needed; they stay as they were. No error.
    /// </summary>
    public int Held { get; init; }

    public IReadOnlyList<Guid> CancelRequests { get; init; } = [];

    /// <summary>The jobs the claim could not move, with why; they stay as they were, and every other job went on.</summary>
    public IReadOnlyList<(Guid JobId, string Name, Exception Error)> Unmovable { get; init; } = [];

    /// <summary>Lost jobs with a parent that end: their end is told, in a transaction of a scope (<see cref="JobEnds"/>).</summary>
    public IReadOnlyList<(JobRow Job, JobNext Next)> EndApart { get; init; } = [];

    /// <summary>What the schedule step did; <see langword="null"/> for a claim without one.</summary>
    public ScheduleStepResult? Schedules { get; init; }
}

/// <summary>The schedules a claim handles, and the names this node knows, which decide whether a forwarding row is followed.</summary>
/// <param name="Schedules">The schedules whose time may be due.</param>
/// <param name="Knows">Whether this node knows a job name, current or former.</param>
internal sealed record ScheduleClaim(IReadOnlyList<ResolvedJobSchedule> Schedules, Func<string, bool> Knows);

/// <summary>A due job the claim may start.</summary>
[SqlRecord("elarion_jobs")]
internal sealed partial record JobCandidate {
    [SqlKey]
    public required Guid Id { get; init; }

    public string? JobKey { get; init; }
}

/// <summary>The queue, the stored name and the due time of the first due job of a queue, for the drain of the test support.</summary>
[SqlRecord("elarion_jobs")]
internal sealed partial record JobQueueName {
    public required string Queue { get; init; }

    public required string Name { get; init; }

    public required DateTimeOffset DueOnUtc { get; init; }
}

/// <summary>
/// A row of the read of a poll: the reasons for a claim, and on PostgreSQL a queue with a due job and whether the one due
/// first has a key.
/// </summary>
[SqlRecord("elarion_jobs")]
internal sealed partial record PollRow {
    public required long Reasons { get; init; }

    public string? Queue { get; init; }

    public required bool Keyed { get; init; }
}

/// <summary>How many jobs of a stored name wait.</summary>
[SqlRecord("elarion_jobs")]
internal sealed partial record JobNameCount {
    public required string Name { get; init; }

    public required long Waiting { get; init; }
}
