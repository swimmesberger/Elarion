using System.Collections.Concurrent;
using Elarion.Abstractions.Coordination;
using Elarion.Abstractions.MultiTenancy;
using Elarion.Abstractions.Pipeline;
using Elarion.Abstractions.Substitution;
using Elarion.Pipeline;
using Elarion.Queues;
using Elarion.Sql;
using Elarion.StoreLoop;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Elarion.Jobs;

/// <summary>
/// What a node that runs messages does for the jobs beside running them, in each store it serves: it enqueues the jobs of the
/// schedules whose time came (spec 0069), and once an hour deletes the ended jobs past their retention.
/// </summary>
/// <remarks>
/// <para>
/// The node keeps a copy of a store's schedule rows and reads them again only when a time is due by the copy, so a poll in which
/// none is sends no statement. A pause or a run that another node made is seen at the next time that comes due. A time that
/// waits for a run under another key is read again at every poll, so the node sees that run end.
/// </para>
/// <para>
/// Where several nodes run, the rows are read before a time that is due is handled, so that nine of ten see without a transaction
/// that it is. The only node goes straight to <see cref="ScheduleStep"/> (ADR-0322), which reads the row as it is in any case.
/// </para>
/// <para>
/// Every node does this. <see cref="ScheduleStep"/> locks the schedule's row, so one of them handles a time and the others see
/// that it is handled.
/// </para>
/// </remarks>
internal sealed class JobUpkeep : BackgroundService {
    /// <summary>The succeeded runs of each schedule the purge keeps, whatever the retention of other jobs (spec 0069, FR-021).</summary>
    public const int ScheduleRunsKept = 20;

    private const int PurgeBatch = 1_000;
    private static readonly TimeSpan PurgeInterval = TimeSpan.FromHours(1);

    // How long a schedule that could not be handled is left alone, or it would be tried at every poll.
    private static readonly TimeSpan HeldAfterError = TimeSpan.FromMinutes(1);

    // An operator's pause that an application transaction has not committed yet holds up its schedule, not the others.
    private static readonly UnitOfWorkOptions StepUnit = new() { LockTimeout = TimeSpan.FromMilliseconds(250) };

    private readonly ConcurrentDictionary<string, StoreSchedules> _stores = new(StringComparer.Ordinal);
    private readonly IServiceScopeFactory _scopes;
    private readonly JobCatalog _catalog;
    private readonly JobRetryPolicies _policies;
    private readonly JobScheduleSet _schedules;
    private readonly IOptionsMonitor<JobsOptions> _options;
    private readonly IOptionsMonitor<QueuesOptions> _queues;
    private readonly TimeProvider _time;
    private readonly ILogger<JobUpkeep> _logger;
    private readonly IConcurrencyFailureClassifier[] _classifiers;
    private readonly INodeHints _hints;
    private readonly IStoreLoop? _storeLoop;
    private readonly JobStoreKind _kind;
    private readonly JobStoreKind? _own;
    private readonly bool _ownTables;
    private int _reads;

    public JobUpkeep(IServiceScopeFactory scopes, JobCatalog catalog, JobRetryPolicies policies, IOptionsMonitor<JobsOptions> options,
        IOptionsMonitor<QueuesOptions> queues, TimeProvider time, ILogger<JobUpkeep> logger,
        IEnumerable<IConcurrencyFailureClassifier> classifiers, INodeHints hints, IStoreLoop? stores = null, IVariableSource? variables = null,
        JobsOwnStoreTables? ownTables = null) {
        _scopes = scopes;
        _catalog = catalog;
        _policies = policies;
        _options = options;
        _queues = queues;
        _time = time;
        _logger = logger;
        _classifiers = [.. classifiers];
        _hints = hints;
        _storeLoop = stores;
        _schedules = new JobScheduleSet(catalog, variables ?? EmptyVariables.Instance, logger);
        _kind = new JobStoreKind(catalog.All, stores is null ? null : false);
        _own = stores is null ? null : new JobStoreKind(catalog.All, true);
        _ownTables = ownTables is not null;
    }

    /// <summary>How often this node read the schedule rows of a store, for the tests that a poll with nothing due reads none.</summary>
    internal int ScheduleReads => Volatile.Read(ref _reads);

    /// <inheritdoc />
    public override Task StartAsync(CancellationToken cancellationToken) {
        if (!_queues.CurrentValue.RunWorker) return Task.CompletedTask;

        Validate("The job worker cannot start:");
        return base.StartAsync(cancellationToken);
    }

    /// <summary>Refuses jobs that cannot run: a policy or a schedule that is not usable, or tables that are missing.</summary>
    public void Validate(string what) {
        _policies.Validate(what);
        // Spec 0069, FR-005: a schedule whose configured value the build would have rejected stops the start.
        _schedules.Validate();
        // Spec 0070, FR-009: the tables of the application's own store come with the migration stream AddElarionJobs
        // registers when the host keeps a store per tenant; a host that registered the jobs before the stores has none.
        if (_own is { IsEmpty: false } && !_ownTables)
            throw new InvalidOperationException(JobStores.OwnTablesMissing(
                $"The job worker cannot start: the jobs {string.Join(", ", _own.Jobs.Select(static job => $"'{job.Name}'"))} "
                + "belong to the application's own store."));
    }

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken) {
        DateTimeOffset? purged = null;
        while (!stoppingToken.IsCancellationRequested) {
            try {
                if (_schedules.Any)
                    await EveryKindAsync(RunSchedulesAsync, "The schedules of the jobs", stoppingToken).ConfigureAwait(false);
                if (purged is not { } last || _time.GetUtcNow() - last >= PurgeInterval) {
                    purged = _time.GetUtcNow();
                    await EveryKindAsync((scopes, token) => PurgeAsync(scopes, _time.GetUtcNow(), _options.CurrentValue, token), "The job purge", stoppingToken).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) {
                return;
            }
            catch (Exception ex) when (IsBusy(ex)) {
                _logger.LogDebug(ex, "The upkeep of the jobs waited for a busy database.");
            }
            catch (Exception ex) {
                // A database that is away for a moment must not end the upkeep.
                _logger.LogError(ex, "The upkeep of the jobs failed.");
            }

            // On the system's clock: the application's says which times are due, not how long a node waits.
            await Task.Delay(_queues.CurrentValue.PollingInterval, stoppingToken).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    // The tenants' stores or the one database, and the application's own store when a job is kept there.
    private async Task EveryKindAsync(Func<IServiceScopeFactory, CancellationToken, Task> work, string what, CancellationToken ct) {
        if (!_kind.IsEmpty) await EveryStore.RunAsync(_storeLoop, _scopes, work, _logger, what, ct).ConfigureAwait(false);
        if (_own is { IsEmpty: false }) await work(_storeLoop!.OwnStore, ct).ConfigureAwait(false);
    }

    private Task RunSchedulesAsync(IServiceScopeFactory scopes, CancellationToken ct) {
        return RunSchedulesAsync(scopes, throws: false, ct);
    }

    /// <summary>
    /// Handles the times of a store's schedules that are due, on its rows as they are now, without running a job: the step of the
    /// test support (spec 0069, FR-031).
    /// </summary>
    /// <returns>The jobs the schedules enqueued.</returns>
    /// <exception cref="InvalidOperationException">A schedule could not be handled.</exception>
    public async Task<IReadOnlyList<Guid>> StartDueSchedulesAsync(IServiceScopeFactory scopes, CancellationToken ct) {
        _stores.Clear();
        return _schedules.Any ? await RunSchedulesAsync(scopes, throws: true, ct).ConfigureAwait(false) : [];
    }

    private async Task<IReadOnlyList<Guid>> RunSchedulesAsync(IServiceScopeFactory scopes, bool throws, CancellationToken ct) {
        await using var scope = scopes.CreateAsyncScope();
        var own = JobStores.ReadsOwnStore(scope.ServiceProvider);
        var kind = own && _own is not null ? _own : _kind;
        ResolvedJobSchedule[] current = [.. _schedules.Current().Where(schedule => kind.Holds(schedule.Job))];
        if (current.Length == 0) return [];

        var now = _time.GetUtcNow();
        await using var store = JobStores.Open(scope.ServiceProvider, own, noTenant: true);
        var known = _stores.GetOrAdd(store.Key, static _ => new StoreSchedules());
        var fresh = known.Rows is null;
        known.Rows ??= await ReadAsync(store, ct).ConfigureAwait(false);
        var due = Decisions(known).Where(static decision => decision.Writes || decision.Action == ScheduleAction.Wait).ToList();
        if (due.Count == 0) return [];

        // Due by the copy: the rows as they are now decide, and the step reads those of a schedule it handles.
        if (!fresh && (_hints.ReachesOtherNodes || due.Exists(static decision => decision.Action == ScheduleAction.Wait)))
            known.Rows = await ReadAsync(store, ct).ConfigureAwait(false);
        List<Guid> enqueued = [];
        var overtaken = false;
        foreach (var decision in Decisions(known).Where(static decision => decision.Writes).ToList()) {
            var name = decision.Schedule.Job.Name;
            try {
                await using var step = scopes.CreateAsyncScope();
                await using var on = JobStores.Open(step.ServiceProvider, own, noTenant: true);
                await using var unit = await on.Services.GetRequiredService<IUnitOfWork>().BeginAsync(StepUnit, ct).ConfigureAwait(false);
                if (await ScheduleStep.RunAsync(on, decision.Schedule, Knows, now, ct).ConfigureAwait(false) is not { } done) {
                    overtaken = true;
                    continue;
                }

                await unit.CommitAsync(ct).ConfigureAwait(false);
                foreach (var row in done.Rows) known.Rows[row.Name] = row;
                if (done.Enqueued is { } id) enqueued.Add(id);
            }
            catch (Exception ex) when (IsBusy(ex)) {
                _logger.LogDebug(ex, "The schedule of the job {JobName} waited for a change of it that has not committed.", name);
            }
            catch (Exception ex) when (ex is not OperationCanceledException && !throws) {
                known.Held[name] = now + HeldAfterError;
                _logger.LogError(ex, "The schedule of the job {JobName} could not be handled; it is tried again in a minute.", name);
            }
            catch (Exception ex) when (ex is not OperationCanceledException) {
                throw new InvalidOperationException($"The schedule of the job '{name}' could not be handled: {ex.Message}", ex);
            }
        }

        // Another writer was here, so the copy is old.
        if (overtaken) known.Rows = null;
        if (enqueued.Count > 0) _logger.LogDebug("The schedules enqueued {Count} job(s).", enqueued.Count);
        return enqueued;

        IEnumerable<ScheduleDecision> Decisions(StoreSchedules from) {
            return current.Where(schedule => !(from.Held.TryGetValue(schedule.Job.Name, out var until) && until > now))
                .Select(schedule => ScheduleDecision.Decide(schedule, from.Rows!, Knows, now));
        }
    }

    private Task<Dictionary<string, ScheduleRead>> ReadAsync(JobStoreCall store, CancellationToken ct) {
        Interlocked.Increment(ref _reads);
        return ScheduleRows.ReadAllAsync(store, ct);
    }

    private bool Knows(string name) => _catalog.TryGetByName(name, out _);

    private bool IsBusy(Exception exception) {
        return UnitOfWorkFailureAnswers.Classify(exception, _classifiers) == ConcurrencyFailureKind.LockNotAvailable;
    }

    /// <summary>
    /// Deletes the ended jobs of a store past their retention (spec 0068, FR-044), in batches. The succeeded runs of a schedule
    /// follow a rule of their own: the last <see cref="ScheduleRunsKept"/> of each schedule stay, and older ones go, however young.
    /// </summary>
    /// <returns>How many it deleted.</returns>
    public async Task<int> PurgeAsync(IServiceScopeFactory scopes, DateTimeOffset now, JobsOptions options, CancellationToken ct) {
        var shortBefore = now - options.SucceededRetention;
        var longBefore = now - options.FailedRetention;
        string[] shortLived = [JobStates.Succeeded, JobStates.Cancelled, JobStates.Superseded];
        string[] longLived = [JobStates.Failed, JobStates.Interrupted];
        await using var scope = scopes.CreateAsyncScope();
        await using var store = JobStores.Open(scope.ServiceProvider, JobStores.ReadsOwnStore(scope.ServiceProvider), noTenant: true);
        var purged = 0;
        int deleted;
        do {
            deleted = await store.Session.ExecuteAsync(
                    $"""
                     DELETE FROM {store.Tables.Jobs} WHERE id IN (
                         SELECT id FROM {store.Tables.Jobs}
                         WHERE ended_on_utc IS NOT NULL
                           AND ((state IN {shortLived} AND ended_on_utc < {shortBefore}
                                 AND NOT (state = {JobStates.Succeeded} AND schedule_name IS NOT NULL))
                             OR (state IN {longLived} AND ended_on_utc < {longBefore} AND NOT holds_key))
                         ORDER BY ended_on_utc
                         LIMIT {PurgeBatch})
                     """,
                    ct)
                .ConfigureAwait(false);
            purged += deleted;
        } while (deleted == PurgeBatch);

        purged += await store.Session.ExecuteAsync(
                $"""
                 DELETE FROM {store.Tables.Jobs} WHERE id IN (
                     SELECT id FROM (
                         SELECT id, row_number() OVER (PARTITION BY schedule_name ORDER BY ended_on_utc DESC, id DESC) AS n
                         FROM {store.Tables.Jobs}
                         WHERE schedule_name IS NOT NULL AND state = {JobStates.Succeeded}) runs
                     WHERE n > {ScheduleRunsKept})
                 """,
                ct)
            .ConfigureAwait(false);
        if (purged > 0) _logger.LogInformation("The job purge deleted {Count} ended job(s).", purged);
        return purged;
    }

    /// <summary>This node's copy of a store's schedule rows, and the schedules it leaves alone after an error.</summary>
    private sealed class StoreSchedules {
        public Dictionary<string, ScheduleRead>? Rows { get; set; }

        public Dictionary<string, DateTimeOffset> Held { get; } = new(StringComparer.Ordinal);
    }
}
