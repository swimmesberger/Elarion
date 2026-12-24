using System.Collections.Concurrent;
using System.Data.Common;
using System.Diagnostics;
using Elarion.Abstractions;
using Elarion.Abstractions.Coordination;
using Elarion.Abstractions.Jobs;
using Elarion.Abstractions.MultiTenancy;
using Elarion.Abstractions.Pipeline;
using Elarion.Abstractions.Resilience;
using Elarion.Abstractions.Serialization;
using Elarion.Abstractions.Substitution;
using Elarion.AmbientTenant;
using Elarion.Sql;
using Elarion.Sql.Stores;
using Elarion.StoreLoop;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Elarion.Jobs;

/// <summary>
/// The job worker of this process (ADR-0221): it polls, claims due jobs of the names it knows, runs each through its
/// handler's pipeline in a scope of its own, writes the ends its handlers do not, renews its lease, takes over the jobs
/// of workers that died, and moves its own running jobs that no run owns, whose ends could not be written while the
/// database was away (FR-033).
/// </summary>
/// <remarks>
/// <para>
/// A run holds no transaction of the worker's: the handler's transaction is the handler's, and for a transactional job it
/// marks the job done itself. A <c>[NoTransaction]</c> job, a host without a unit of work and a response that is no
/// <see cref="Result"/> come back without that mark; the worker then writes the end, and writes it again while it holds
/// the lease if the database refused it. Every failed end is written in a transaction of the worker's own, guarded by the
/// job's id, its worker and its attempt.
/// </para>
/// <para>
/// Under a store per tenant the worker goes through every store the node serves (ADR-0164), with a worker row and a lease
/// in each; a run enters the tenant of its store, and on a host with one database the tenant the job was enqueued in.
/// The application's own store, which the loop across stores supplies and which keeps the jobs of the whole application
/// (spec 0070), is one store more, polled, swept and purged as the others, with the jobs kept there only; a job of a
/// tenant's store is never claimed there, nor one of the own store in a tenant's. The limit per node counts the runs of
/// every store.
/// </para>
/// </remarks>
internal sealed class JobWorker : BackgroundService {
    private readonly IServiceScopeFactory _scopes;
    private readonly JobCatalog _catalog;
    private readonly IOptionsMonitor<JobsOptions> _options;
    private readonly JobTimings _timings;
    private readonly TimeProvider _time;
    private readonly JobWakeUp _wakeUp;
    private readonly IElarionJsonSerialization _json;
    private readonly ILogger<JobWorker> _logger;
    private readonly IStoreLoop? _storeLoop;
    private readonly ISqlHints? _hints;
    private readonly JobChangeFeed? _changes;
    // The host's count of job ends beside the job store's metric: the workflow store's runs (spec 0083, FR-048).
    private readonly IJobEndCount? _endCount;
    // Read when a statement failed, to tell SQLite's busy database from a failure (JobStatements.IsSqliteBusy).
    private readonly IConcurrencyFailureClassifier[] _classifiers;
    private readonly JobScheduleSet _schedules;
    // The work of packages on the job store, done in each store with the purge (IJobStoreUpkeep).
    private readonly IJobStoreUpkeep[] _upkeeps;
    private readonly HashSet<string> _knownSet;
    // Spec 0104: the roles this process holds, whose jobs it runs beside those of no role.
    private readonly JobRoles _roles;

    /// <summary>
    /// Whether this worker is the test support's drain (spec 0068, FR-049): its runs tell a workflow run to replay its
    /// method a second time after each advance and fail the test when the steps differ (spec 0083, FR-041).
    /// </summary>
    internal bool IsTestDrain { get; init; }
    private readonly Func<string, bool> _knows;
    // The jobs of the stores a loop across stores reaches, or of the one database; and those of the application's own
    // store where the host keeps stores apart and has such jobs (spec 0070), null otherwise.
    private readonly JobStoreKind _main;
    private readonly JobStoreKind? _own;
    private readonly bool _ownTables;

    private readonly ConcurrentDictionary<string, JobStoreWorker> _stores = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<Guid, JobRunState> _runs = new();
    private readonly Dictionary<string, JobRetryPolicy> _policies = new(StringComparer.Ordinal);
    private readonly List<string> _policyGaps = [];
    private readonly string[] _known;
    private readonly string[] _queues;
    private readonly bool _ordered;
    private readonly CancellationTokenSource _renewalStop = new();
    private readonly CancellationTokenSource _crash = new();
    private readonly Func<IServiceScopeFactory, CancellationToken, Task> _poll;
    private readonly Func<IServiceScopeFactory, CancellationToken, Task> _purge;
    private readonly Func<IServiceScopeFactory, CancellationToken, Task> _countWaiting;
    private readonly ConcurrentDictionary<string, long> _waiting = new(StringComparer.Ordinal);
    private volatile bool _waitingMissed;
    private Task _renewal = Task.CompletedTask;
    private volatile bool _crashed;
    private int _claims;
    private int _polls;
    private int _waitingReads;
    private int _hintsTaken;
    private int _listenings;

    public JobWorker(
        IServiceScopeFactory scopes,
        JobCatalog catalog,
        IOptionsMonitor<JobsOptions> options,
        JobTimings timings,
        TimeProvider time,
        JobWakeUp wakeUp,
        IElarionJsonSerialization json,
        ILogger<JobWorker> logger,
        IEnumerable<ResiliencePolicyMetadataRegistration> policies,
        IEnumerable<IConcurrencyFailureClassifier> classifiers,
        IStoreLoop? storeLoop = null,
        IVariableSource? variables = null,
        ISqlHints? hints = null,
        JobsOwnStoreTables? ownStoreTables = null,
        JobChangeFeed? changes = null,
        IEnumerable<IJobStoreUpkeep>? upkeeps = null,
        IJobEndCount? endCount = null,
        IRoleLeaseRegistry? roles = null) {
        _scopes = scopes;
        _roles = new JobRoles(roles);
        _endCount = endCount;
        _upkeeps = upkeeps is null ? [] : [.. upkeeps];
        _catalog = catalog;
        _options = options;
        _timings = timings;
        _time = time;
        _wakeUp = wakeUp;
        _json = json;
        _logger = logger;
        _storeLoop = storeLoop;
        _hints = hints;
        _changes = changes is { IsActive: true } ? changes : null;
        _classifiers = classifiers as IConcurrencyFailureClassifier[] ?? [.. classifiers];
        _poll = Repeated(PollAsync, "The job claim");
        _purge = Repeated(PurgeAsync, "The job purge");
        _countWaiting = Repeated(CountWaitingAsync, "The count of waiting jobs", () => _waitingMissed = true);
        _known = catalog.All.SelectMany(static job => job.Aliases.Prepend(job.Name)).Distinct(StringComparer.Ordinal)
            .ToArray();
        _queues = DeclaredQueues.All(catalog.All);
        _ordered = catalog.All.Any(static job => job.InOrder);
        _knownSet = new HashSet<string>(_known, StringComparer.Ordinal);
        _knows = _knownSet.Contains;
        _main = new JobStoreKind(catalog.All, storeLoop is null ? null : false);
        var own = new JobStoreKind(catalog.All, true);
        _own = storeLoop is null || own.IsEmpty ? null : own;
        _ownTables = ownStoreTables is not null;
        // The schedules resolve their placeholders through the source [NodeTimer] resolves through; a host without
        // one reads the values as written, and a placeholder then takes its default.
        _schedules = new JobScheduleSet(catalog, variables ?? EmptyVariables.Instance, logger);

        var byName = policies.GroupBy(static p => p.Metadata.Name, StringComparer.Ordinal)
            .ToDictionary(static g => g.Key, static g => g.Last().Metadata, StringComparer.Ordinal);
        foreach (var job in catalog.All) {
            if (job.RetryPolicy is not { } name) continue;

            if (byName.TryGetValue(name, out var metadata))
                _policies[job.Name] = JobRetryPolicy.Of(metadata);
            else
                _policyGaps.Add($"The job '{job.Name}' ({job.HandlerType.Name} of module {job.Module}) retries by the "
                                + $"resilience policy '{name}', which no composed module declares with [ResiliencePolicy].");
        }
    }

    /// <summary>The jobs this process runs now, by id.</summary>
    internal int RunningCount => _runs.Count;

    /// <summary>How many claim transactions this process opened.</summary>
    internal int Claims => Volatile.Read(ref _claims);

    /// <summary>How many polls this process made, idle ones included, for tests that wait for a number of them.</summary>
    internal int Polls => Volatile.Read(ref _polls);

    /// <summary>How often this process read the schedule rows of its stores (spec 0069).</summary>
    internal int ScheduleReads => _stores.Values.Sum(static store => store.ScheduleReads);

    /// <summary>How often this process counted the waiting jobs for the metrics.</summary>
    internal int WaitingReads => Volatile.Read(ref _waitingReads);

    /// <summary>How many hints of other nodes woke this worker (spec 0073); a hint for a queue it has no place for does not.</summary>
    internal int HintsTaken => Volatile.Read(ref _hintsTaken);

    /// <summary>How often this worker's node began to listen for hints, the first time included.</summary>
    internal int Listenings => Volatile.Read(ref _listenings);

    /// <summary>How many polls this process made in each store, by store.</summary>
    internal IReadOnlyDictionary<string, int> PollsByStore =>
        _stores.ToDictionary(static s => s.Key, static s => s.Value.Polls);

    /// <summary>
    /// Whether this worker would start a job of <paramref name="queue"/> now: its loop runs, it runs the queue, and it has
    /// a free place for it (spec 0073, FR-010), and it holds the job's <paramref name="role"/> if it has one (spec 0104). Read without a lock; a place that is taken meanwhile costs a poll.
    /// </summary>
    internal bool CanStart(string queue, string? role = null) {
        if (_crashed || !_roles.MayRun(role) || Array.BinarySearch(_queues, queue, StringComparer.Ordinal) < 0) return false;

        var options = _options.CurrentValue;
        var running = 0;
        var inQueue = 0;
        foreach (var run in _runs.Values) {
            if (run.Job.Queue != EventJobs.Queue) running++;
            if (run.Job.Queue == queue) inQueue++;
        }

        // The deliveries of events have places of their own (spec 0104, FR-005).
        if (queue != EventJobs.Queue && running >= options.MaxConcurrentJobs) return false;

        return options.PerNodeOf(queue) is not { } perNode || inQueue < perNode;
    }

    /// <summary>A hint of another node arrived: wakes the worker for the store it names if it has a place for its queue.</summary>
    internal void Hinted(string name) {
        if (!JobHints.TryRead(name, out var store, out var queue) || !CanStart(queue)) return;

        Interlocked.Increment(ref _hintsTaken);
        _wakeUp.SignalStore(store);
    }

    /// <summary>
    /// One poll of every store, as the loop makes it, on a worker whose loop does not run: for the tests that look at what
    /// one claim starts and how many statements it sends (spec 0084). The jobs it claims run as in the loop.
    /// </summary>
    internal Task PollOnceAsync(CancellationToken ct) {
        return PollStoresAsync(null, ct);
    }

    /// <summary>The node listens for hints from now on: the worker looks into every store once.</summary>
    internal void BeganListening() {
        Interlocked.Increment(ref _listenings);
        _wakeUp.Signal();
    }

    /// <summary>The worker ids of this process, by store.</summary>
    internal IReadOnlyDictionary<string, Guid> WorkerIds =>
        _stores.Where(static s => s.Value.IsRegistered).ToDictionary(static s => s.Key, static s => s.Value.WorkerId);

    /// <inheritdoc />
    public override Task StartAsync(CancellationToken cancellationToken) {
        if (_policyGaps.Count > 0)
            throw new InvalidOperationException("The job worker cannot start:"
                                                + string.Concat(_policyGaps.Select(static g => Environment.NewLine + "- " + g)));

        // Spec 0069, FR-005: a schedule whose configured value the build would have rejected stops the start.
        _schedules.Validate();
        RefuseWithoutOwnTables();
        WarnUndeclaredOrder();
        return base.StartAsync(cancellationToken);
    }

    // Specs 0084 and 0093: a priority or a weight of a queue no job of the build declares orders nothing, which a misspelt
    // name in the configuration would leave unnoticed. A limit of such a queue is left alone, as before priorities.
    private void WarnUndeclaredOrder() {
        var undeclared = _options.CurrentValue.Queues
            .Where(queue => (queue.Value.Priority != 0 || queue.Value.Weight != JobQueueOptions.DefaultWeight)
                            && Array.BinarySearch(_queues, queue.Key, StringComparer.Ordinal) < 0)
            .Select(static queue => $"'{queue.Key}'")
            .Order(StringComparer.Ordinal)
            .ToList();
        if (undeclared.Count == 0) return;

        _logger.LogWarning(
            "The configuration gives the queues {Queues} a priority or a weight (Elarion:Jobs:Queues:{{name}}:Priority, "
            + "Elarion:Jobs:Queues:{{name}}:Weight), but no job of this application declares them, so it orders nothing. The "
            + "declared queues are {Declared}.",
            string.Join(", ", undeclared), string.Join(", ", _queues.Select(static queue => $"'{queue}'")));
    }

    /// <summary>
    /// Handles the times of the schedules that are due, in one claim of the store, without running a job: the step of
    /// the test support (spec 0069, FR-031), on a host whose own worker is off. The jobs it enqueues wait for
    /// <see cref="DrainAsync"/>.
    /// </summary>
    /// <returns>The jobs the schedules enqueued.</returns>
    internal async Task<IReadOnlyList<Guid>> StartDueSchedulesAsync(IServiceScopeFactory scopes, CancellationToken ct) {
        if (!_schedules.Any) return [];

        _schedules.Validate();
        RefuseWithoutOwnTables();
        var store = await StoreAsync(scopes, ct).ConfigureAwait(false);
        var kind = KindOf(store);
        if (kind.IsEmpty) return [];

        // The test support moves the clock between calls: what it reads now is the store as it is.
        store.ScheduleRows = null;
        var now = _time.GetUtcNow();
        if (await DueSchedulesAsync(store, now, ct).ConfigureAwait(false) is not { } due) return [];

        await store.RegisterAsync(_timings, ct).ConfigureAwait(false);
        try {
            var result = await store.ClaimAsync(kind.Known, [], _catalog, static () => new NodeRoom([], 0), static _ => null, _time,
                    Random.Shared.NextDouble, _json.Options, _timings, due, ct)
                .ConfigureAwait(false);
            if (result.Schedules is { Errors: [var (name, error), ..] })
                throw new InvalidOperationException($"The schedule of the job '{name}' could not be handled: {error.Message}",
                    error);

            return result.Schedules?.Enqueued ?? [];
        }
        finally {
            try {
                await store.UnregisterAsync(CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex) {
                LogUnregisterFailure(ex, "The schedule step");
            }
        }
    }

    // Spec 0070, FR-009: the tables of the application's own store come with the migration stream AddElarionJobs
    // registers when the host keeps a store per tenant; a host that registered the jobs before the stores has none.
    private void RefuseWithoutOwnTables() {
        if (_own is null || _ownTables) return;

        throw new InvalidOperationException(JobStores.OwnTablesMissing(
            $"The job worker cannot start: the jobs {string.Join(", ", _own.Jobs.Select(static job => $"'{job.Name}'"))} "
            + "belong to the application's own store."));
    }

    /// <summary>
    /// Stops this process as a crash would: no further claim, renewal or write, and no shutdown of the running handlers,
    /// which may still finish; what they write in their own transactions is guarded by the attempt. For tests of the
    /// takeover.
    /// </summary>
    internal void Crash() {
        _crashed = true;
        _crash.Cancel();
    }

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken) {
        if (_catalog.All.Count == 0) return;

        using var loop = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken, _crash.Token);
        var renewalToken = CancellationTokenSource.CreateLinkedTokenSource(_renewalStop.Token, _crash.Token).Token;
        _renewal = Task.Run(() => RenewLoopAsync(renewalToken), CancellationToken.None);
        _wakeUp.Worker = this;
        // Spec 0073: the hints of other nodes wake the worker, on one connection of the node's (FR-013).
        var listening = _hints is not null && _options.CurrentValue.WakeOtherNodes
            ? _hints.Listen(JobHints.Channel, new HintListener(this))
            : null;
        try {
            await LoopAsync(loop.Token).ConfigureAwait(false);
        }
        finally {
            if (ReferenceEquals(_wakeUp.Worker, this)) _wakeUp.Worker = null;
            if (listening is not null) {
                try {
                    await listening.DisposeAsync().ConfigureAwait(false);
                }
                catch (Exception ex) {
                    _logger.LogDebug(ex, "The job worker's listening for hints did not end cleanly.");
                }
            }
        }
    }

    private async Task LoopAsync(CancellationToken token) {
        var lastPurge = DateTimeOffset.MinValue;
        long? lastWaitingRead = null;
        // Null: every store; otherwise the stores hints of other nodes named (spec 0073).
        IReadOnlyCollection<string>? stores = null;
        while (!token.IsCancellationRequested) {
            try {
                await PollStoresAsync(stores, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) {
                break;
            }
            catch (Exception ex) when (JobStatements.IsSqliteBusy(ex, _classifiers)) {
                // A long transaction holds SQLite's write lock: the next poll tries again.
                _logger.LogDebug(ex, "The job claim waited for a busy database.");
            }
            catch (Exception ex) {
                _logger.LogError(ex, "The job claim failed.");
            }

            var now = _time.GetUtcNow();
            if (now - lastPurge >= _timings.PurgeInterval) {
                lastPurge = now;
                try {
                    await EveryKindAsync(_purge, "The job purge", token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) {
                    break;
                }
                catch (Exception ex) {
                    _logger.LogError(ex, "The job purge failed.");
                }
            }

            // FR-048: the count of waiting jobs only while a listener records it, so an idle worker without one reads
            // nothing more. Timed by the process's clock, not the application's, which a test may move.
            if (JobTelemetry.WaitingObserved
                && (lastWaitingRead is not { } read || Stopwatch.GetElapsedTime(read) >= _timings.WaitingRefresh)) {
                lastWaitingRead = Stopwatch.GetTimestamp();
                try {
                    await RefreshWaitingAsync(token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) {
                    break;
                }
                catch (Exception ex) {
                    _logger.LogWarning(ex, "The job worker could not count the waiting jobs for its metrics.");
                }
            }

            try {
                stores = await _wakeUp.WaitAsync(_options.CurrentValue.PollingInterval, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) {
                break;
            }
        }
    }

    // Every store, or only those hints named: a store this node has not polled yet makes it poll every store.
    private async Task PollStoresAsync(IReadOnlyCollection<string>? stores, CancellationToken ct) {
        var known = new List<JobStoreWorker>();
        if (stores is not null)
            foreach (var key in stores) {
                if (!_stores.TryGetValue(key, out var store)) {
                    known = null;
                    break;
                }

                known.Add(store);
            }

        if (stores is null || known is null) {
            await EveryKindAsync(_poll, "The job claim", ct).ConfigureAwait(false);
            return;
        }

        foreach (var store in known) {
            try {
                await _poll(store.Scopes, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (_storeLoop is not null && !ct.IsCancellationRequested) {
                // As the loop across stores reports a store's failure: the others go on.
                LogStoreFailure(ex, "The job claim", store.Key);
            }
        }
    }

    // The work in every store: through the loop across stores, or once on one database; and in the application's own
    // store where the host keeps one with jobs (spec 0070). A kind of store without jobs is not looked into.
    private async Task EveryKindAsync(Func<IServiceScopeFactory, CancellationToken, Task> work, string what,
        CancellationToken ct) {
        if (!_main.IsEmpty) await EveryStore.RunAsync(_storeLoop, _scopes, work, _logger, what, ct).ConfigureAwait(false);

        if (_own is null) return;

        try {
            await work(_storeLoop!.OwnStore, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && !JobStatements.IsSqliteBusy(ex, _classifiers)) {
            // As the loop across stores reports a store's failure: the others went on.
            LogStoreFailure(ex, what, JobStores.OwnKey);
        }
    }

    // Work the loop makes again at its next round (the claim, the purge, the count of waiting jobs): SQLite's busy
    // database, which a transaction longer than the driver's wait for the write lock makes, is waited out at debug level
    // in the store that met it (FR-036). Caught here, before the loop across stores sees it, which would log it as the
    // failure of a tenant's store, and before the loop's own catch, which logs every other failure as an error.
    private Func<IServiceScopeFactory, CancellationToken, Task> Repeated(
        Func<IServiceScopeFactory, CancellationToken, Task> work, string what, Action? busy = null) {
        return async (scopes, ct) => {
            try {
                await work(scopes, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested && JobStatements.IsSqliteBusy(ex, _classifiers)) {
                _logger.LogDebug(ex, "{Work} waited for a busy database.", what);
                busy?.Invoke();
            }
        };
    }

    // A worker row that could not be removed: its lease expires instead, which is all a busy database costs.
    private void LogUnregisterFailure(Exception ex, string who) {
        if (JobStatements.IsSqliteBusy(ex, _classifiers))
            _logger.LogDebug(ex, "{Who} waited for a busy database and did not remove its worker row; its lease expires "
                                 + "instead.", who);
        else
            _logger.LogWarning(ex, "{Who} could not remove its worker row; its lease expires instead.", who);
    }

    private void LogStoreFailure(Exception ex, string what, string key) {
        if (key.Length == 0)
            _logger.LogError(ex, "{Work} failed in the application's own store.", what);
        else
            _logger.LogError(ex, "{Work} failed in the store of tenant {TenantId}.", what, key);
    }

    // The kind of a store: the application's own where the host keeps stores apart and the store is not a tenant's.
    private JobStoreKind KindOf(JobStoreWorker store) {
        return _storeLoop is not null && store.Key.Length == 0 ? _own ?? Empty : _main;
    }

    private static readonly JobStoreKind Empty = new([], true);

    /// <summary>
    /// Starts no further job, waits for the running ones up to <see cref="JobsOptions.ShutdownGrace"/>, then cancels their
    /// tokens and writes how each ended (FR-039). The lease is renewed until the last one ended.
    /// </summary>
    public override async Task StopAsync(CancellationToken cancellationToken) {
        await base.StopAsync(cancellationToken).ConfigureAwait(false);
        if (_crashed) return;

        var running = Task.WhenAll(_runs.Values.Select(static run => run.Completion));
        await Task.WhenAny(running, Task.Delay(_options.CurrentValue.ShutdownGrace, cancellationToken))
            .ConfigureAwait(false);
        foreach (var run in _runs.Values) run.Stop(StopReason.ShutDown);

        await Task.WhenAny(running, Task.Delay(Timeout.Infinite, cancellationToken)).ConfigureAwait(false);
        await _renewalStop.CancelAsync().ConfigureAwait(false);
        try {
            await _renewal.ConfigureAwait(false);
        }
        catch (OperationCanceledException) {
            // The renewal ends with its token.
        }

        JobTelemetry.ForgetWaiting(this);
        foreach (var store in _stores.Values) {
            try {
                await store.UnregisterAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) {
                LogUnregisterFailure(ex, "The job worker");
            }
        }
    }

    /// <summary>
    /// Runs the due jobs of one store on the caller's behalf, one at a time in the order the claim takes them (the queues'
    /// priorities, then the due times, spec 0084), through the hosted loop's own claim, run and end (FR-049): the drain of
    /// the test support, on a host whose own worker is off. The queues' weights share places among them and change nothing
    /// here, where one job runs at a time until none is due (spec 0093, FR-019).
    /// Registers a worker row of its own for the drain and removes it before it returns, so the next test finds none.
    /// </summary>
    /// <param name="scopes">The store's scopes.</param>
    /// <param name="maxRuns">How many runs the drain makes before it refuses to go on.</param>
    /// <param name="ct">Cancels the drain, its claim, and the token of a running handler as a shutdown does.</param>
    /// <returns>Every attempt it made, in order.</returns>
    /// <exception cref="InvalidOperationException">
    /// A job names a resilience policy no module declares; or <paramref name="maxRuns"/> runs were made and a job is
    /// still due, which names it.
    /// </exception>
    internal async Task<IReadOnlyList<JobAttemptReport>> DrainAsync(IServiceScopeFactory scopes, int maxRuns,
        CancellationToken ct) {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxRuns, 1);
        if (_policyGaps.Count > 0)
            throw new InvalidOperationException("The due jobs cannot run:"
                                                + string.Concat(_policyGaps.Select(static g => Environment.NewLine + "- " + g)));

        var reports = new List<JobAttemptReport>();
        if (_catalog.All.Count == 0) return reports;

        var store = await StoreAsync(scopes, ct).ConfigureAwait(false);
        var kind = KindOf(store);
        if (kind.IsEmpty) return reports;

        await store.RegisterAsync(_timings, ct).ConfigureAwait(false);
        try {
            var empty = 0;
            while (true) {
                // Spec 0084: the queues' priorities as the claim reads them, at every claim.
                var queues = _options.CurrentValue.Queues;
                var next = await store.NextDueAsync(kind.Known, _time.GetUtcNow(),
                        queue => queues.TryGetValue(queue, out var options) ? options.Priority : 0, ct)
                    .ConfigureAwait(false);
                if (next is not { } due) {
                    if (_ordered && await store.FreeBlockedAsync(ct).ConfigureAwait(false) > 0) continue;

                    return reports;
                }

                if (reports.Count >= maxRuns) {
                    var name = _catalog.TryGetByName(due.Name, out var descriptor) ? descriptor.Name : due.Name;
                    var runs = reports.Count(report => report.Job.Name == name || report.Job.Name == due.Name);
                    throw new InvalidOperationException(
                        $"The due jobs did not run out after {maxRuns} runs: the job '{name}' is still due, after "
                        + $"{runs} of the runs. A job that enqueues itself again whenever it runs is due forever; give it "
                        + "a delay and move the test's clock, or end the chain in the test.");
                }

                // No schedule step: the drain runs what is due, and only the test's move of the clock starts schedules.
                var result = await store.ClaimAsync(kind.Known, [], _catalog, () => new NodeRoom([new QueueRoom(due.Queue, 1)], 1),
                        static _ => null, _time, Random.Shared.NextDouble, _json.Options, _timings, null, ct)
                    .ConfigureAwait(false);
                if (!result.Registered)
                    throw new InvalidOperationException(
                        "The worker row of the drain was removed while it ran: another job worker shares the database. "
                        + "Run the due jobs on a host whose every worker is off (Elarion:Jobs:RunWorker = false).");

                foreach (var (jobId, jobName, error) in result.Unmovable)
                    _logger.LogError(error, "The job worker could not move the job {JobId} ({JobName}) of a lost run.",
                        jobId, jobName);

                if (result.Claimed is not [var job]) {
                    // The read saw a job the claim did not take: only a move of a lost run can change that.
                    if (result.Moved + result.Unowned == 0 || ++empty > 3) return reports;

                    continue;
                }

                empty = 0;
                if (Start(store, job) is not { } run) continue;

                // The caller's token reaches the running handler as a shutdown does: the job waits again, no attempt used up.
                await using (ct.Register(static state => ((JobRunState)state!).Stop(StopReason.ShutDown), run)
                                 .ConfigureAwait(false))
                    await run.Completion.ConfigureAwait(false);
                reports.Add(await ReportAsync(run, ct).ConfigureAwait(false));
            }
        }
        finally {
            try {
                await store.UnregisterAsync(CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex) {
                LogUnregisterFailure(ex, "The drain");
            }
        }
    }

    private async Task<JobAttemptReport> ReportAsync(JobRunState run, CancellationToken ct) {
        await using var scope = run.Store.Scopes.CreateAsyncScope();
        var row = await run.Store.Tables
            .FindAsync(scope.ServiceProvider.GetRequiredService<ISqlSession>(), run.Job.Id, ct)
            .ConfigureAwait(false);
        return new JobAttemptReport {
            Job = (row ?? run.Job).ToInfo(_catalog), Command = run.Command, Attempt = run.Job.Attempt, Error = run.Error,
            Postponed = run.Postponed
        };
    }

    public override void Dispose() {
        JobTelemetry.ForgetWaiting(this);
        // A host disposed without a stop: the renewal must not outlive the services it uses.
        _renewalStop.Cancel();
        _renewalStop.Dispose();
        _crash.Dispose();
        base.Dispose();
    }

    // The store of a scope factory: the tenant's under a store per tenant; the application's own for one in no tenant
    // there, whose scopes then are the own store's whatever the caller passed (the test support passes the host's).
    private async Task<JobStoreWorker> StoreAsync(IServiceScopeFactory scopes, CancellationToken ct) {
        string key;
        await using (var scope = scopes.CreateAsyncScope())
            key = _storeLoop is null ? "" : scope.ServiceProvider.GetService<ITenantContext>()?.TenantId ?? "";
        if (_stores.TryGetValue(key, out var existing)) return existing;

        var tables = JobTables.Default;
        if (_storeLoop is not null && key.Length == 0) {
            scopes = _storeLoop.OwnStore;
            tables = JobTables.Own;
        }

        await using var on = scopes.CreateAsyncScope();
        var provider = await JobStatements.ProviderOfAsync(on.ServiceProvider.GetRequiredService<ISqlSession>(), ct)
            .ConfigureAwait(false);
        return _stores.GetOrAdd(key, new JobStoreWorker(key, scopes, provider, tables, _changes, _endCount, _roles));
    }

    private async Task PollAsync(IServiceScopeFactory scopes, CancellationToken ct) {
        var store = await StoreAsync(scopes, ct).ConfigureAwait(false);
        var kind = KindOf(store);
        if (kind.IsEmpty) return;

        if (!store.IsRegistered) await store.RegisterAsync(_timings, ct).ConfigureAwait(false);

        var options = _options.CurrentValue;
        var running = _runs.Values.ToList();
        var now = _time.GetUtcNow();
        Interlocked.Increment(ref _polls);
        store.CountPoll();
        if (_ordered) await store.FreeBlockedWhenDueAsync(_wakeUp.OrderMisses, _timings, ct).ConfigureAwait(false);

        // The jobs this store's runs own, taken before the read and the claim: a running job of this worker that is not
        // among them has no run, and the claim moves it (FR-033).
        var owned = running.Where(run => ReferenceEquals(run.Store, store)).Select(static run => run.Job.Id).ToHashSet();
        // An idle poll reads only: the claim's write transaction opens when the read finds work, or when the lease is due
        // for renewal, so the claim's renewal still gets past a long SQLite transaction first (FR-036). A claim that the
        // read asked for does what the read found; one for a schedule or the renewal was made without it and does everything.
        var free = Room(kind, options, running);
        var queuesWithRoom = free.Queues.Append(free.Events.GetValueOrDefault()).Where(static room => room.Room > 0)
            .Select(static room => room.Queue).ToList();
        // A schedule's time that is due by this node's copy of the rows makes the claim, which handles it under its lock;
        // while none is, the schedules send no statement (spec 0069).
        var schedules = await DueSchedulesAsync(store, now, ct).ConfigureAwait(false);
        var (reasons, due) = schedules is null && !store.RenewalDue(_timings)
            ? await store.HasWorkAsync(kind.Known, queuesWithRoom, owned, now, ct).ConfigureAwait(false)
            : PollRead.Skipped;
        if ((reasons & ~ClaimReasons.Cancels) == ClaimReasons.None) {
            if (reasons.HasFlag(ClaimReasons.Cancels))
                StopForRequests(await store.ReadCancelRequestsAsync(ct).ConfigureAwait(false));
            await WarnUnknownAsync(store, kind, now, ct).ConfigureAwait(false);
            return;
        }

        var result = await store.ClaimAsync(
                kind.Known, owned, _catalog, () => Room(kind, options, _runs.Values.ToList()),
                queue => options.Queues.TryGetValue(queue, out var limits) ? limits.AcrossNodes : null,
                _time, Random.Shared.NextDouble, _json.Options, _timings, schedules, ct, reasons, due)
            .ConfigureAwait(false);
        Interlocked.Increment(ref _claims);
        if (result.Schedules is { } scheduled) Scheduled(store, scheduled, now);
        if (!result.Registered) {
            LoseRuns(store, result.WorkerId, "was given up by another worker's sweep");
            store.GivenUp(result.WorkerId);
            return;
        }

        if (result.Moved > 0)
            _logger.LogInformation("The job worker took over {Count} job(s) of workers that stopped renewing their lease.",
                result.Moved);

        foreach (var (jobId, name, error) in result.Unmovable)
            _logger.LogError(error, "The job worker could not move the job {JobId} ({JobName}) of a lost run; it stays as "
                                    + "it is, and the other jobs go on.", jobId, name);

        // No error: an application's transaction that is still open held a lock their move needed.
        if (result.Held > 0)
            _logger.LogDebug(
                "The job worker left {Count} job(s) of lost runs to its next claim: an open transaction holds a lock "
                + "their move needs.", result.Held);

        if (result.Unowned > 0)
            _logger.LogWarning(
                "The job worker found {Count} running job(s) of its own that none of its runs owned, because their ends "
                + "could not be written or a claim's answer was lost; they run again by the rules of a lost run.",
                result.Unowned);

        StopForRequests(result.CancelRequests);
        foreach (var job in result.Claimed) Start(store, job);

        await WarnUnknownAsync(store, kind, now, ct).ConfigureAwait(false);
    }

    // What this node may start while `running` run, those of every store: the limits are the node's (spec 0070). The
    // priorities and the weights are read at every claim as the limits are (specs 0084 and 0093).
    private static NodeRoom Room(JobStoreKind kind, JobsOptions options, List<JobRunState> running) {
        var places = Math.Max(0, options.MaxConcurrentJobs - running.Count(static run => run.Job.Queue != EventJobs.Queue));
        var queues = new List<QueueRoom>(kind.Queues.Length);
        QueueRoom? events = null;
        foreach (var queue in kind.Queues) {
            options.Queues.TryGetValue(queue, out var limits);
            var left = Math.Max(0, (options.PerNodeOf(queue) ?? int.MaxValue) - running.Count(run => run.Job.Queue == queue));
            if (queue == EventJobs.Queue) {
                events = new QueueRoom(queue, left);
                continue;
            }

            var room = Math.Min(left, places);
            queues.Add(new QueueRoom(queue, room, limits?.Priority ?? 0, limits?.Weight ?? JobQueueOptions.DefaultWeight));
        }

        return new NodeRoom(queues, places) { Events = events };
    }

    // The schedules whose time is due, decided on this node's copy of the rows and, when one is, on the rows as they are
    // now: a pause, a resume or a run that another node made is seen at the next time that comes due, by one read. A time
    // that waits for a run under another key is read again at every poll, so the node sees that run end; only a decision
    // on the rows as they are now that writes makes the claim.
    private async Task<ScheduleClaim?> DueSchedulesAsync(JobStoreWorker store, DateTimeOffset now, CancellationToken ct) {
        if (!_schedules.Any) return null;

        var current = _schedules.Current();
        if (current.Count == 0) return null;

        // The schedules of the jobs kept in this kind of store (spec 0070); on one database every one.
        var kind = KindOf(store);
        if (_storeLoop is not null) {
            current = [.. current.Where(schedule => kind.Holds(schedule.Job))];
            if (current.Count == 0) return null;
        }

        var fresh = store.ScheduleRows is null;
        var rows = store.ScheduleRows ?? await store.ReadSchedulesAsync(ct).ConfigureAwait(false);
        if (!Decisions(rows).Any(static decision => decision.Writes || decision.Action == ScheduleAction.Wait)) return null;

        if (!fresh) rows = await store.ReadSchedulesAsync(ct).ConfigureAwait(false);
        var acting = Decisions(rows).Where(static decision => decision.Writes)
            .Select(static decision => decision.Schedule).ToList();
        return acting.Count == 0 ? null : new ScheduleClaim(acting, _knows);

        IEnumerable<ScheduleDecision> Decisions(Dictionary<string, ScheduleRead> read) {
            return current.Where(schedule => !store.ScheduleHeld(schedule.Job.Name, now))
                .Select(schedule => ScheduleDecision.Decide(schedule, read, _knows, now));
        }
    }

    private void Scheduled(JobStoreWorker store, ScheduleStepResult result, DateTimeOffset now) {
        if (store.ScheduleRows is { } rows)
            foreach (var row in result.Rows)
                rows[row.Name] = row;

        foreach (var (name, error) in result.Errors) {
            // Not before a minute, or a schedule that cannot be handled would make every poll a claim.
            store.HoldSchedule(name, now + TimeSpan.FromMinutes(1));
            _logger.LogError(error, "The schedule of the job {JobName} could not be handled; it is tried again in a minute.",
                name);
        }

        if (result.Enqueued.Count > 0)
            _logger.LogDebug("The job worker enqueued {Count} run(s) of schedules.", result.Enqueued.Count);
    }

    // A job kept in a store it does not belong in (one of the application's own store in a tenant's, or the reverse) is
    // named here too: no claim of that store takes it.
    private async Task WarnUnknownAsync(JobStoreWorker store, JobStoreKind kind, DateTimeOffset now, CancellationToken ct) {
        if (store.UnknownCheckDue(now, _timings)) {
            var unknown = await store.UnknownOverdueAsync(kind.Known, now, _timings, ct).ConfigureAwait(false);
            if (unknown.Count > 0)
                _logger.LogWarning(
                    "Jobs of names this application does not know are overdue and wait untouched: {Names}. Deploy the "
                    + "version that declares them, switch their module on, or list a renamed job's former name in its "
                    + "Aliases.", string.Join(", ", unknown));
        }
    }

    private async Task PurgeAsync(IServiceScopeFactory scopes, CancellationToken ct) {
        var store = await StoreAsync(scopes, ct).ConfigureAwait(false);
        var options = _options.CurrentValue;
        var purged = await store.PurgeAsync(_time.GetUtcNow(), options.SucceededRetention, options.FailedRetention, ct)
            .ConfigureAwait(false);
        if (purged > 0) _logger.LogInformation("The job purge deleted {Count} ended job(s).", purged);

        // The work of the packages on the job store, in the same store: at the worker's start, and at every purge.
        foreach (var upkeep in _upkeeps) {
            try {
                var scope = scopes.CreateAsyncScope();
                int due;
                await using (scope.ConfigureAwait(false))
                    due = await upkeep.RunAsync(scope.ServiceProvider, ct).ConfigureAwait(false);
                if (due > 0) _wakeUp.Signal();
            }
            catch (Exception ex) when (!ct.IsCancellationRequested && !JobStatements.IsSqliteBusy(ex, _classifiers)) {
                if (store.Key.Length == 0)
                    _logger.LogError(ex, "{Work} failed.", upkeep.What);
                else
                    _logger.LogError(ex, "{Work} failed in the store of tenant {TenantId}.", upkeep.What, store.Key);
            }
        }
    }

    // Every current name answers, with zero when none waits, so a series does not vanish; a former name counts under the
    // current one, and a name this application does not know is left out.
    private async Task RefreshWaitingAsync(CancellationToken ct) {
        _waiting.Clear();
        _waitingMissed = false;
        await EveryKindAsync(_countWaiting, "The count of waiting jobs", ct).ConfigureAwait(false);
        // A store that was busy counted nothing: the series keep their last values rather than drop to zero.
        if (_waitingMissed) return;

        var byName = _catalog.All.ToDictionary(static job => job.Name, static _ => 0L, StringComparer.Ordinal);
        foreach (var (name, count) in _waiting)
            if (_catalog.TryGetByName(name, out var descriptor))
                byName[descriptor.Name] += count;
        JobTelemetry.PublishWaiting(this, byName);
        Interlocked.Increment(ref _waitingReads);
    }

    private async Task CountWaitingAsync(IServiceScopeFactory scopes, CancellationToken ct) {
        var store = await StoreAsync(scopes, ct).ConfigureAwait(false);
        foreach (var row in await store.CountWaitingAsync(ct).ConfigureAwait(false))
            _waiting.AddOrUpdate(row.Name, row.Waiting, (_, sum) => sum + row.Waiting);
    }

    private async Task RenewLoopAsync(CancellationToken ct) {
        // The loop looks four times per renewal, so a lease that lapses is let go of soon after it lapsed.
        var tick = TimeSpan.FromTicks(Math.Max(TimeSpan.FromMilliseconds(10).Ticks, _timings.RenewInterval.Ticks / 4));
        while (!ct.IsCancellationRequested) {
            foreach (var store in _stores.Values) {
                // Due since the last renewal that got through, a claim's included: an idle node renews once per interval.
                if (store.IsRegistered && store.Renewal is not { IsCompleted: false } && store.RenewalDue(_timings))
                    store.Renewal = RenewAsync(store, ct);

                if (store.MustLetGo(_timings)) {
                    store.LetGo();
                    LoseRuns(store, store.WorkerId, "could not renew its lease");
                }
            }

            try {
                await Task.Delay(tick, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) {
                return;
            }
        }
    }

    private async Task RenewAsync(JobStoreWorker store, CancellationToken ct) {
        try {
            var (workerId, renewed, cancels) = await store.RenewAsync(_timings, ct).ConfigureAwait(false);
            if (!renewed) {
                // About the worker this renewal renewed only: a poll may have registered a new one meanwhile.
                LoseRuns(store, workerId, "was given up by another worker's sweep");
                store.GivenUp(workerId);
                return;
            }

            StopForRequests(cancels);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) {
            // Stopping.
        }
        catch (Exception ex) when (JobStatements.IsSqliteBusy(ex, _classifiers)) {
            _logger.LogDebug(ex, "The job worker's lease renewal waited for a busy database.");
        }
        catch (Exception ex) {
            _logger.LogWarning(ex, "The job worker could not renew its lease.");
        }
    }

    // FR-035: a worker that lost its lease cancels its runs' tokens before another may take them over; the runs of that
    // worker only, never those of a registration made since.
    private void LoseRuns(JobStoreWorker store, Guid workerId, string why) {
        var lost = _runs.Values.Where(run => ReferenceEquals(run.Store, store) && run.WorkerId == workerId).ToList();
        if (lost.Count == 0) return;

        _logger.LogWarning("The job worker {Why}; it cancels its {Count} running job(s).", why, lost.Count);
        foreach (var run in lost) run.Stop(StopReason.LeaseLost);
    }

    private void StopForRequests(IReadOnlyList<Guid> ids) {
        foreach (var id in ids)
            if (_runs.TryGetValue(id, out var run))
                run.Stop(StopReason.CancelRequested);
    }

    private JobRunState? Start(JobStoreWorker store, JobRow job) {
        if (!_catalog.TryGetByName(job.Name, out var descriptor)) return null;

        var run = new JobRunState(job, store, descriptor);
        // Known to the shutdown before it starts, so a shutdown waits for every run it can see. A run starts from no
        // ambient state of its caller's (an activity, a tenant), as in the hosted loop also when a test drains.
        Task<Task> start;
        using (ExecutionContext.SuppressFlow())
            start = new Task<Task>(() => RunAsync(run));
        run.Completion = start.Unwrap();
        _runs[job.Id] = run;
        start.Start(TaskScheduler.Default);
        return run;
    }

    private async Task RunAsync(JobRunState run) {
        try {
            await RunCoreAsync(run).ConfigureAwait(false);
        }
        catch (Exception ex) {
            _logger.LogError(ex, "The job worker failed to run the job {JobId} ({JobName}).", run.Job.Id, run.Job.Name);
        }
        finally {
            _runs.TryRemove(run.Job.Id, out _);
            run.Dispose();
            _wakeUp.Signal();
        }
    }

    // The attempt's span covers the run and the write of its end, so the outcome it carries is the one that committed.
    private async Task RunCoreAsync(JobRunState run) {
        var started = Stopwatch.GetTimestamp();
        using var activity = JobTelemetry.StartAttempt(run.Job, run.Descriptor.Name);
        var outcome = await AttemptAsync(run).ConfigureAwait(false);
        run.Outcome = outcome;
        if (outcome is null) {
            // Nothing was written: a crash, or an end the worker gave up; the next claim or a sweep moves the job.
            if (!_crashed) JobTelemetry.EndAttempt(activity, null, "The end of the attempt could not be written.");
            return;
        }

        JobTelemetry.EndAttempt(activity, outcome, outcome == JobTelemetry.TakenOver
            ? "Another worker took the job over while the attempt ran; the attempt changed nothing."
            : IsPostponement(outcome, run.Error) ? null : run.Error?.Message);
        JobTelemetry.RecordAttempt(run.Descriptor.Name, run.Job.Queue, outcome, Stopwatch.GetElapsedTime(started));
    }

    // Spec 0092, FR-029: an attempt that asked to run later did not fail, also when a newer job then took the job's place.
    private static bool IsPostponement(string outcome, AppError? error) {
        return outcome is JobTelemetry.Postponed or JobTelemetry.Superseded && error is not null
                                                                            && JobError.TryGetRetryAfter(error, out _);
    }

    // Runs the attempt and writes its end: the attempt's outcome, or null when no end committed.
    private async Task<string?> AttemptAsync(JobRunState run) {
        var job = run.Job;
        // Spec 0104, FR-010 and FR-011: the role may have moved since the claim. Its new holder takes the job, which
        // counts no failure and keeps its due time, so its place in the queue.
        if (!_roles.MayRun(job.Role)) {
            _logger.LogDebug("The job {JobId} ({JobName}) waits again: this process no longer holds its role {Role}.",
                job.Id, job.Name, job.Role);
            return await WriteEndAsync(run, new JobNext {
                State = JobStates.Waiting, DueAt = job.DueOnUtc, Failures = job.Failures, Losses = job.Losses
            }, failedAttempt: false).ConfigureAwait(false);
        }

        var descriptor = run.Descriptor;
        var policy = _policies.TryGetValue(descriptor.Name, out var named) ? named : JobRetryPolicy.Default;
        using var timeout = policy.Timeout is { } limit
            ? TimeProvider.System.CreateTimer(static state => ((JobRunState)state!).Stop(StopReason.Timeout), run, limit,
                Timeout.InfiniteTimeSpan)
            : null;

        AppError? error;
        Exception? thrown = null;
        bool completedInTransaction;
        DateTimeOffset? completedAt;
        var failsForGood = false;
        var endsCancelled = false;
        JobWait? wait;
        string? answer;
        var scope = run.Store.Scopes.CreateAsyncScope();
        await using (scope.ConfigureAwait(false)) {
            using var tenant = TenantLabel.Enter(scope.ServiceProvider, job.TenantId);
            object command;
            try {
                command = descriptor.Deserialize(job.Command, _json.Options);
            }
            catch (Exception ex) {
                // A stored command that cannot be read cannot be run by trying again.
                _logger.LogError(ex, "The stored command of the job {JobId} ({JobName}) cannot be read.", job.Id, job.Name);
                run.Error = AppError.Internal($"The stored command cannot be read: {ex.Message}", "job.unreadable");
                return await WriteEndAsync(run, new JobNext {
                    State = JobStates.Failed, Failures = job.Failures + 1, Losses = job.Losses, Error = run.Error
                }, failedAttempt: true).ConfigureAwait(false);
            }

            run.Command = command;
            var jobRun = scope.ServiceProvider.GetRequiredService<JobRun>();
            // The completion, the progress and the state of the run (spec 0082), on the scope's session.
            using var store = new SqlJobRun(scope.ServiceProvider.GetRequiredService<ISqlSession>(), run.Store.Scopes,
                run.Store.Provider, run.Store.Tables, job.Id, descriptor.Name, run.WorkerId, job.Attempt, _time, _json,
                _logger, run.Store.Changes, JobChange.Of(job, run.Store.Key));
            jobRun.Begin(command, job.Id, job.Attempt, store, job.PlannedFor, store);
            // A workflow run records a step that keeps failing on the last attempt, and replays twice on a test's drain (spec 0083).
            jobRun.IsLastAttempt = job.Failures + 1 >= policy.Attempts;
            jobRun.IsTestDrain = IsTestDrain;
            // A job that a workflow run waits for keeps its handler's answer for the run (spec 0083, FR-012).
            if (job.ParentId is not null && descriptor.SerializeAnswer is { } serializeAnswer)
                jobRun.ExpectAnswer(response => serializeAnswer(response, _json.Options));
            // A schedule's job in a tenant's store runs once per tenant already: the loop across tenants of this scope
            // refuses inside it (spec 0069, FR-023). The application's own store has the key of no tenant: a job there is
            // not marked.
            if (job.ScheduleName is not null && run.Store.Key.Length > 0)
                jobRun.ScheduleInTenant = descriptor.Name;
            using var longTransaction = descriptor.RunsInTransaction
                ? TimeProvider.System.CreateTimer(WarnLongTransaction, run, _timings.LongTransaction, Timeout.InfiniteTimeSpan)
                : null;
            try {
                error = await descriptor.DispatchAsync(scope.ServiceProvider, command, run.Token).ConfigureAwait(false);
            }
            catch (JobTakenOverException ex) {
                // The worker expects it: the attempt was taken over and its transaction rolled back.
                _logger.LogDebug(ex, "The job {JobId} ({JobName}) was taken over while attempt {Attempt} ran.", job.Id,
                    job.Name, job.Attempt);
                return _crashed ? null : JobTelemetry.TakenOver;
            }
            catch (Exception ex) {
                thrown = ex;
                error = null;
            }
            finally {
                // No report is written after the handler returned; the one held back goes with the end (FR-022).
                run.Progress = store.CloseProgress();
                run.LatestProgress = store.LatestProgress;
            }

            completedInTransaction = jobRun.CompletedInTransaction;
            completedAt = store.CompletedAt;
            // The end of the run wakes the worker (RunAsync), whose next poll then frees the next job of the key.
            if (descriptor.InOrder && completedInTransaction && store.MayHaveMissedOrder) _wakeUp.OrderMissed();
            failsForGood = jobRun.FailsForGood;
            endsCancelled = jobRun.EndsCancelled;
            wait = jobRun.Wait;
            answer = jobRun.Answer;
        }

        if (_crashed) return null;

        // A workflow run that waits for its step's job, a signal or a time (spec 0083, FR-012, FR-018, FR-021, FR-022): the
        // run waits, without a failure, until its time or until what it waits for makes it due.
        if (error is null && thrown is null && wait is not null)
            return await WriteEndAsync(run, new JobNext {
                State = JobStates.Waiting, DueAt = wait.Until, Failures = job.Failures, Losses = job.Losses
            }, failedAttempt: false, wait as SqlJobWait).ConfigureAwait(false);

        if (error is null && thrown is null) {
            if (completedInTransaction) {
                // The handler's transaction marked the job done and committed: the end is counted here, once.
                JobTelemetry.RecordWritten(descriptor.Name, job.Queue, JobStates.Succeeded, failedAttempt: false, _endCount);
                run.Store.Changes?.Changed(JobChange.Ended(job, JobStates.Succeeded, run.Store.Key,
                    completedAt ?? _time.GetUtcNow(), descriptor.Name, run.LatestProgress));
                return JobTelemetry.Succeeded;
            }

            return await WriteEndAsync(run,
                    new JobNext {
                        State = JobStates.Succeeded, Failures = job.Failures, Losses = job.Losses, Answer = answer
                    },
                    failedAttempt: false)
                .ConfigureAwait(false);
        }

        var reason = run.Reason;
        // A workflow run that was cancelled ends as cancelled once it stopped, or ran its undos (spec 0083, FR-028).
        var end = endsCancelled && error is not null
            ? RunEnd.Cancelled
            : reason switch {
                StopReason.CancelRequested => RunEnd.Cancelled,
                StopReason.LeaseLost => RunEnd.Lost,
                // Spec 0092: the handler answered, so its answer counts also when a shutdown or a timeout came meanwhile. A
                // workflow run that answers an error ends by its own rule (spec 0083, FR-024).
                _ when !failsForGood && error is not null && JobError.TryGetRetryAfter(error, out _) => RunEnd.Postponed,
                StopReason.ShutDown => RunEnd.ShutDown,
                _ => RunEnd.Failed
            };
        var failure = error
                      ?? (reason == StopReason.Timeout
                          ? AppError.Internal($"The attempt ran longer than its timeout of {policy.Timeout}.", "job.timeout")
                          : JobErrorText.OfException(thrown!));
        run.Error = failure;
        if (end == RunEnd.Failed && thrown is not null)
            _logger.LogWarning(thrown, "The job {JobId} ({JobName}) failed in attempt {Attempt}.", job.Id, job.Name,
                job.Attempt);

        if (end == RunEnd.Postponed) {
            var postponed = JobOutcomes.Postpone(job, failure, descriptor.MaxPostponed, _time.GetUtcNow());
            // Past its limit the job failed, and says so instead of what the handler answered.
            if (postponed.Error is { } tooLong) run.Error = tooLong;
            return await WriteEndAsync(run, postponed, failedAttempt: false).ConfigureAwait(false);
        }

        var next = JobOutcomes.Next(end, failure, job.Failures, job.Losses, policy, descriptor.OnInterrupted,
            _time.GetUtcNow(), Random.Shared.NextDouble);
        // A workflow run whose method answered an error, or that broke a rule of workflows, ends now (spec 0083, FR-024).
        if (end == RunEnd.Failed && failsForGood && error is not null && next.Waits)
            next = new JobNext { State = JobStates.Failed, Failures = job.Failures + 1, Losses = job.Losses, Error = failure };
        return await WriteEndAsync(run, next, failedAttempt: end == RunEnd.Failed).ConfigureAwait(false);
    }

    // The worker's own transaction, guarded by the attempt; written again while the lease holds if the database refused.
    // Anything else would fail again the same way: the end is given up, and the next claim moves the job, which no run
    // then owns, by the rules of a lost run. Answers the attempt's outcome, taken_over when the fence matched no row, or
    // null when nothing committed; what committed is counted once, here.
    // wait: what a workflow run waits for (spec 0083, FR-012, FR-018), asked under its lock before the run's end is written.
    private async Task<string?> WriteEndAsync(JobRunState run, JobNext next, bool failedAttempt, SqlJobWait? wait = null) {
        while (!_crashed) {
            try {
                await using var scope = run.Store.Scopes.CreateAsyncScope();
                var database = scope.ServiceProvider.GetRequiredService<ISqlDatabase>();
                await using var tx = await database.BeginTransactionAsync(CancellationToken.None).ConfigureAwait(false);
                if (_crashed) return null;

                var now = _time.GetUtcNow();
                var end = next;
                if (wait is not null
                    && await wait.IsOverAsync(tx, run.Store.Tables, run.Store.Provider, run.Job.Id, CancellationToken.None)
                        .ConfigureAwait(false))
                    end = next with { DueAt = now };

                var written = await JobRules.EndAsync(tx, run.Store.Provider, run.Store.Tables, run.Job, run.WorkerId, end,
                        run.Descriptor, _json.Options, now, CancellationToken.None, run.Progress)
                    .ConfigureAwait(false);
                if (written is not null && next.QueueHold is { } hold) {
                    // Spec 0092, FR-013: between two claims, as a pause, so no claim that began before starts a job of the
                    // queue after this commits. Only once the end is written: that write may wait for an application's
                    // open transaction, and with the lock every node's claims would wait with it (spec 0068, FR-033).
                    await JobStatements.TakeClaimLockAsync(tx, run.Store.Provider, run.Store.Tables, CancellationToken.None)
                        .ConfigureAwait(false);
                    await JobStatements.HoldQueueAsync(tx, run.Store.Tables, run.Job.Queue, hold, CancellationToken.None)
                        .ConfigureAwait(false);
                }

                if (_crashed) return null;

                await tx.CommitAsync(CancellationToken.None).ConfigureAwait(false);
                if (written is null) {
                    _logger.LogDebug("The job {JobId} ({JobName}) was taken over before attempt {Attempt} ended.",
                        run.Job.Id, run.Job.Name, run.Job.Attempt);
                    return JobTelemetry.TakenOver;
                }

                run.Postponed = next.Postponed is not null && written == JobStates.Waiting;
                JobTelemetry.RecordWritten(run.Descriptor.Name, run.Job.Queue, written, failedAttempt, _endCount);
                if (run.Postponed) JobTelemetry.RecordPostponed(run.Descriptor.Name, run.Job.Queue);
                // Spec 0082, FR-028: ended, or waiting again after a failed attempt, once it committed.
                run.Store.Changes?.Changed(JobChange.Ended(run.Job, written, run.Store.Key, now, run.Descriptor.Name,
                    run.LatestProgress, run.Postponed));
                return run.Postponed ? JobTelemetry.Postponed : JobTelemetry.AttemptOutcome(written, failedAttempt);
            }
            catch (Exception ex) when (ex is not DbException) {
                _logger.LogError(ex, "The end of the job {JobId} ({JobName}) could not be written; the next claim moves "
                                     + "the job as a lost run.", run.Job.Id, run.Job.Name);
                return null;
            }
            catch (Exception ex) {
                if (!run.Store.HoldsLease(run.WorkerId, _timings)) {
                    _logger.LogWarning(ex, "The end of the job {JobId} ({JobName}) could not be written, and the worker "
                                           + "no longer holds its lease: the job runs again once the database is back, "
                                           + "taken over by another worker or moved by this one's next claim.",
                        run.Job.Id, run.Job.Name);
                    return null;
                }

                // The lease holds, so the loop writes the end again until it gets through: a busy database is waited out.
                if (JobStatements.IsSqliteBusy(ex, _classifiers))
                    _logger.LogDebug(ex, "The end of the job {JobId} ({JobName}) waited for a busy database; trying again.",
                        run.Job.Id, run.Job.Name);
                else
                    _logger.LogWarning(ex, "The end of the job {JobId} ({JobName}) could not be written; trying again.",
                        run.Job.Id, run.Job.Name);
                await Task.Delay(_timings.EndRetryDelay).ConfigureAwait(false);
            }
        }

        return null;
    }

    private void WarnLongTransaction(object? state) {
        var run = (JobRunState)state!;
        _logger.LogWarning(
            "The job {JobId} ({JobName}) has held its command transaction for more than {Seconds} seconds. On SQLite it "
            + "blocks every other write meanwhile; long work belongs in a [NoTransaction] handler.",
            run.Job.Id, run.Job.Name, _timings.LongTransaction.TotalSeconds);
    }
}

/// <summary>
/// How a hint of another node reaches the worker (spec 0073): a hint for a queue the worker has a free place for wakes it
/// to look into the store the hint names; every other hint is left, since the worker polls when a place frees. When the
/// node begins to listen, again after a broken connection too, the worker looks into every store once, because the hints
/// sent meanwhile are gone.
/// </summary>
internal sealed class HintListener(JobWorker worker) : ISqlHintListener {
    /// <inheritdoc />
    public void Received(string name) {
        worker.Hinted(name);
    }

    /// <inheritdoc />
    public void Listening() {
        worker.BeganListening();
    }
}

/// <summary>Why a run's token was cancelled; the first reason wins.</summary>
internal enum StopReason {
    None,
    CancelRequested,
    ShutDown,
    LeaseLost,
    Timeout
}

/// <summary>One run of a job on this process.</summary>
internal sealed class JobRunState(JobRow job, JobStoreWorker store, JobDescriptor descriptor) : IDisposable {
    private readonly CancellationTokenSource _cts = new();
    private int _reason;
    private int _disposed;

    public JobRow Job { get; } = job;

    public JobStoreWorker Store { get; } = store;

    public JobDescriptor Descriptor { get; } = descriptor;

    /// <summary>The worker that claimed the run: every write of the run is guarded by it.</summary>
    public Guid WorkerId { get; } = job.WorkerId!.Value;

    public CancellationToken Token => _cts.Token;

    public StopReason Reason => (StopReason)Volatile.Read(ref _reason);

    public Task Completion { get; set; } = Task.CompletedTask;

    /// <summary>The command the run read, once it read it.</summary>
    public object? Command { get; set; }

    /// <summary>The error the attempt ended with; <see langword="null"/> when its handler succeeded.</summary>
    public AppError? Error { get; set; }

    /// <summary>Whether the attempt postponed its job and that end committed (spec 0092).</summary>
    public bool Postponed { get; set; }

    /// <summary>The progress report the throttle held back when the handler returned, which the end writes (spec 0082).</summary>
    public JobProgressValue? Progress { get; set; }

    /// <summary>The run's latest progress report, written or held back, for its client event (spec 0082).</summary>
    public JobProgressValue? LatestProgress { get; set; }

    /// <summary>The attempt's outcome as the metrics name it, or <see langword="null"/> when no end committed.</summary>
    public string? Outcome { get; set; }

    public void Stop(StopReason reason) {
        if (Interlocked.CompareExchange(ref _reason, (int)reason, 0) != 0) return;

        if (Volatile.Read(ref _disposed) != 0) return;

        try {
            _cts.Cancel();
        }
        catch (ObjectDisposedException) {
            // The run ended meanwhile.
        }
    }

    public void Dispose() {
        if (Interlocked.Exchange(ref _disposed, 1) == 0) _cts.Dispose();
    }
}
