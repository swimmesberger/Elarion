using System.Collections.Concurrent;
using System.Diagnostics;
using Elarion.Abstractions.MultiTenancy;
using Elarion.Abstractions.Pipeline;
using Elarion.Abstractions.Stores;
using Elarion.Sql;
using Elarion.StoreLoop;
using Elarion.WorkerStores;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Elarion.Journals;

/// <summary>
/// Runs the consumers of every journal on this node (ADR-0275), in every store the node serves. It numbers what was
/// appended, takes the slices that fall to it, and leads each through its entries; a lease per store tells the other nodes
/// that it lives.
/// </summary>
/// <remarks>
/// A node that runs no consumers (<see cref="JournalsOptions.RunWorker"/>) only says at its start which ones it knows, so a
/// new one starts there and not when the first node that runs it comes.
/// </remarks>
internal sealed class JournalWorker : BackgroundService, IHostedLifecycleService {
    private static readonly TimeSpan BehindRefresh = TimeSpan.FromSeconds(15);
    private static readonly Woken Everything = new(true, null);

    private readonly IServiceScopeFactory _scopes;
    private readonly JournalCatalog _catalog;
    private readonly IOptionsMonitor<JournalsOptions> _options;
    private readonly TimeProvider _time;
    private readonly JournalDatabase _database;
    private readonly JournalWakeUp _wakeUp;
    private readonly JournalHints _hints;
    private readonly ILogger<JournalWorker> _logger;
    private readonly IStoreLoop? _storeLoop;
    private readonly IServiceScopeFactory? _ownStore;
    private readonly IConcurrencyFailureClassifier[] _classifiers;
    private readonly bool _runs;
    private readonly ConcurrentDictionary<string, JournalStoreWorker> _stores = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<long, Task> _running = new();
    private readonly CancellationTokenSource _crash = new();
    private CancellationTokenSource _stopping = new();
    private Task? _ending;
    private JournalRunner _runner;
    private long _runId;
    private int _places;
    private volatile bool _wasFull;

    public JournalWorker(IServiceScopeFactory scopes, JournalCatalog catalog, IOptionsMonitor<JournalsOptions> options, TimeProvider time,
        JournalDatabase database, JournalWakeUp wakeUp, JournalHints hints, ILogger<JournalWorker> logger,
        IEnumerable<IConcurrencyFailureClassifier> classifiers, IStoreLoop? storeLoop = null, JournalsOwnStoreTables? ownTables = null) {
        _scopes = scopes;
        _catalog = catalog;
        _options = options;
        _time = time;
        _database = database;
        _wakeUp = wakeUp;
        _hints = hints;
        _logger = logger;
        _storeLoop = storeLoop;
        // A host that added the journals before its stores has no tables there, and every append to them says so.
        _ownStore = ownTables is null ? null : storeLoop?.OwnStore;
        _classifiers = [.. classifiers];
        // Read once: whether this node runs consumers is decided when the host starts.
        _runs = options.CurrentValue.RunWorker;
        _runner = new JournalRunner(options, time, logger, _stopping.Token);
    }

    /// <summary>Whether this node runs consumers, which a test that runs them itself must not race.</summary>
    internal bool Runs => _runs;

    /// <summary>How often this node looked into its stores.</summary>
    internal int Polls => _stores.Values.Sum(static store => store.Polls);

    /// <summary>How often it was the turn of its stores, whether this node looked or rested, for the tests that it rests.</summary>
    internal int Turns => _stores.Values.Sum(static store => store.Turns);

    /// <summary>Whether this node rests in each of its stores (ADR-0322).</summary>
    internal bool Rests => !_stores.IsEmpty && _stores.Values.All(static store => store.Rests);

    /// <summary>How long this node waits between two rounds of upkeep when it runs no consumers.</summary>
    internal TimeSpan UpkeepWithoutConsumers =>
        _stores.Values.Select(static store => store.UpkeepWithoutConsumers).DefaultIfEmpty(JournalStoreWorker.UpkeepInterval).Min();

    /// <summary>How many slices this node has.</summary>
    internal int SliceCount => _stores.Values.Sum(static store => store.SliceCount);

    /// <summary>Whether no other worker lives in the store, so nobody has to be told of an append.</summary>
    internal bool IsAlone(string store) {
        return _stores.TryGetValue(store, out var worker) && worker.IsAlone;
    }

    /// <summary>The id this node is registered under in the store, or <see langword="null"/>.</summary>
    internal Guid? WorkerId(string store) {
        return _stores.TryGetValue(store, out var worker) && worker.IsRegistered ? worker.Lease.Id : null;
    }

    internal void Reassign(string store) {
        if (_stores.TryGetValue(store, out var worker)) worker.Reassign();
    }

    /// <summary>One round of upkeep in every store, for the tests.</summary>
    internal Task TidyAsync(CancellationToken ct) {
        return EveryStoreAsync(async (scopes, token) => await (await StoreAsync(scopes, token).ConfigureAwait(false)).TidyAsync(token).ConfigureAwait(false), ct);
    }

    /// <inheritdoc />
    public override Task StartAsync(CancellationToken cancellationToken) {
        // Afresh, so a host that stopped can start again.
        _stopping = new CancellationTokenSource();
        _ending = null;
        _runner = new JournalRunner(_options, _time, _logger, _stopping.Token);
        _stores.Clear();
        return base.StartAsync(cancellationToken);
    }

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken) {
        if (_catalog.Consumers.Count == 0 && (!_runs || _catalog.Journals.Count == 0)) return;

        using var loop = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken, _crash.Token);
        try {
            if (!_runs) {
                await PrepareAsync(loop.Token).ConfigureAwait(false);
                return;
            }

            if (_catalog.Consumers.Count == 0) {
                await TendAsync(loop.Token).ConfigureAwait(false);
                return;
            }

            _wakeUp.Worker = this;
            await using var listening = _hints.Listen(this);
            await LoopAsync(loop.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (loop.IsCancellationRequested) {
            // The host stops; StopAsync waits for the runs.
        }
        catch (Exception ex) when (loop.IsCancellationRequested) {
            // The same, whatever the database makes of that. The host would throw it from its stop.
            _logger.LogDebug(ex, "The journals' worker failed while the host stopped.");
        }
        finally {
            if (ReferenceEquals(_wakeUp.Worker, this)) _wakeUp.Worker = null;
        }
    }

    // Until it succeeded once: the database may not be migrated yet. The first append does it otherwise.
    private async Task PrepareAsync(CancellationToken ct) {
        while (true) {
            try {
                await EveryStoreAsync(async (scopes, token) => {
                    await using var scope = scopes.CreateAsyncScope();
                    await using var store = JournalStoreCall.Open(scope.ServiceProvider);
                    await scope.ServiceProvider.GetRequiredService<SqlJournalStore>().PrepareAsync(store, token).ConfigureAwait(false);
                }, ct).ConfigureAwait(false);
                return;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested) {
                _logger.LogDebug(ex, "The consumers of the journals could not be stored yet; trying again.");
            }

            await Task.Delay(_options.CurrentValue.PollingInterval * 5, ct).ConfigureAwait(false);
        }
    }

    // Journals that are only read as streams still let their old entries go.
    private async Task TendAsync(CancellationToken ct) {
        while (true) {
            await Task.Delay(UpkeepWithoutConsumers, _time, ct).ConfigureAwait(false);
            try {
                await TidyAsync(ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested) {
                _logger.LogError(ex, "The upkeep of the journals failed; the next round tries again.");
            }
        }
    }

    private async Task LoopAsync(CancellationToken ct) {
        var woken = Everything;
        var counted = 0L;
        while (true) {
            ct.ThrowIfCancellationRequested();
            try {
                _wasFull = false;
                if (woken.Stores is not { } named || named.Any(store => !_stores.ContainsKey(store)))
                    await EveryStoreAsync(async (scopes, token) => await PollAsync(await StoreAsync(scopes, token).ConfigureAwait(false), woken, token)
                        .ConfigureAwait(false), ct).ConfigureAwait(false);
                else
                    foreach (var store in named)
                        await PollAsync(_stores[store], woken, ct).ConfigureAwait(false);

                if (JournalTelemetry.BehindObserved && (counted == 0 || Stopwatch.GetElapsedTime(counted) > BehindRefresh)) {
                    counted = Stopwatch.GetTimestamp();
                    await CountBehindAsync(ct).ConfigureAwait(false);
                }
            }
            catch (Exception ex) when (!ct.IsCancellationRequested) {
                _logger.LogError(ex, "The journals could not be read; the next poll tries again.");
                // The round may have ended before the turn of a store that was told to look.
                foreach (var store in _stores.Values) store.LookNext();
            }

            woken = await _wakeUp.WaitAsync(_options.CurrentValue.PollingInterval, ct).ConfigureAwait(false);
        }
    }

    // In each tenant's store and the application's own, or once on one database.
    private async Task EveryStoreAsync(Func<IServiceScopeFactory, CancellationToken, Task> work, CancellationToken ct) {
        await EveryStore.RunAsync(_storeLoop, _scopes, work, _logger, "The look into the journals", ct).ConfigureAwait(false);
        if (_ownStore is not null) await work(_ownStore, ct).ConfigureAwait(false);
    }

    private async Task PollAsync(JournalStoreWorker store, Woken woken, CancellationToken ct) {
        try {
            await store.PollAsync((slice, page) => Start(store, slice, page), woken.Tells(store.Key), ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (StoreDialect.IsBusy(ex, _classifiers)) {
            _logger.LogDebug(ex, "The look into the journals waited for a busy database.");
        }
    }

    private async Task<JournalStoreWorker> StoreAsync(IServiceScopeFactory scopes, CancellationToken ct) {
        var key = "";
        if (_storeLoop is not null) {
            await using var inside = scopes.CreateAsyncScope();
            key = inside.ServiceProvider.GetService<ITenantContext>()?.TenantId ?? "";
        }

        if (_stores.TryGetValue(key, out var known)) return known;

        await using var scope = scopes.CreateAsyncScope();
        var dialect = await _database.DialectAsync(scope.ServiceProvider.GetRequiredService<ISqlSession>(), ct).ConfigureAwait(false);
        var tables = _storeLoop is not null && key.Length == 0 ? JournalTables.Own : JournalTables.Default;
        return _stores.GetOrAdd(key, new JournalStoreWorker(key, scopes, dialect, tables, _catalog, _database, _options, _time, _hints, _logger, _classifiers));
    }

    // ---- Runs -------------------------------------------------------------------------------------

    private bool Start(JournalStoreWorker store, WatchedSlice slice, EntryPage? page) {
        // The loop across stores visits several at once, and they share the node's places.
        if (Interlocked.Increment(ref _places) > _options.CurrentValue.MaxConcurrency) {
            Interlocked.Decrement(ref _places);
            _wasFull = true;
            return false;
        }

        var run = Interlocked.Increment(ref _runId);
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _running[run] = done.Task;
        // The loop's own flow does not travel into the handlers.
        ThreadPool.UnsafeQueueUserWorkItem(static state => _ = state.Worker.RunAsync(state.Store, state.Lease, state.Slice, state.Page, state.Run, state.Done),
            (Worker: this, Store: store, slice.Lease, Slice: slice, Page: page, Run: run, Done: done), false);
        return true;
    }

    private async Task RunAsync(JournalStoreWorker store, WorkerLease lease, WatchedSlice slice, EntryPage? page, long run, TaskCompletionSource done) {
        try {
            await _runner.RunAsync(store, lease, slice, page).ConfigureAwait(false);
        }
        finally {
            Interlocked.Decrement(ref _places);
            _running.TryRemove(run, out _);
            // The slice may have more, or another node waits for it; the place of a full node may serve any store.
            if (_wasFull && _stores.Count > 1) _wakeUp.SignalAll();
            else if (_wasFull || slice.LetGo || slice.Seen < slice.Consumer.Journal.Last) _wakeUp.Signal(store.Key);
            done.SetResult();
        }
    }

    /// <summary>
    /// On SQLite the grace begins here, for every worker of the host at once. The host asks them to stop one after the other, and a handler
    /// of one may hold the file that another waits for in its stop, so nobody would cancel it.
    /// </summary>
    public Task StoppingAsync(CancellationToken cancellationToken) {
        if (_stores.Values.Any(static store => store.HasOneWriter)) _ending = EndRunsAsync(cancellationToken);
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task StartingAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    /// <inheritdoc />
    public Task StartedAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    /// <inheritdoc />
    public Task StoppedAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    /// <summary>
    /// Starts nothing more, lets the running handlers go on for <see cref="JournalsOptions.ShutdownGrace"/>, then cancels them,
    /// and lets go of its slices.
    /// </summary>
    public override async Task StopAsync(CancellationToken cancellationToken) {
        await (_ending ?? EndRunsAsync(cancellationToken)).ConfigureAwait(false);
        JournalTelemetry.ForgetBehind(this);
        foreach (var store in _stores.Values)
            try {
                await store.UnregisterAsync().ConfigureAwait(false);
            }
            catch (Exception ex) {
                _logger.LogDebug(ex, "The journals' worker could not remove its registration; its lease ends instead.");
            }
    }

    private async Task EndRunsAsync(CancellationToken ct) {
        var ended = EndedAsync();
        // Asked only when something runs: a host whose settings cannot be read stops too, and throws what it threw at its start.
        if (!ended.IsCompleted) await Task.WhenAny(ended, Task.Delay(_options.CurrentValue.ShutdownGrace, ct)).ConfigureAwait(false);
        await _stopping.CancelAsync().ConfigureAwait(false);
        await ended.ConfigureAwait(false);

        // The loop is part of it: on SQLite it may wait for the file that a running handler holds.
        async Task EndedAsync() {
            await base.StopAsync(ct).ConfigureAwait(false);
            await Task.WhenAll(_running.Values).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Stops this process as a crash would: no further look, renewal or move of a position. For tests of the takeover.
    /// </summary>
    internal void Crash() {
        _crash.Cancel();
        foreach (var store in _stores.Values) store.Crash();
    }

    private async Task CountBehindAsync(CancellationToken ct) {
        var behind = new ConcurrentDictionary<string, long>(StringComparer.Ordinal);
        await EveryStoreAsync(async (scopes, token) => {
            foreach (var (consumer, entries) in await (await StoreAsync(scopes, token).ConfigureAwait(false)).BehindAsync(token).ConfigureAwait(false))
                behind.AddOrUpdate(consumer, entries, (_, sum) => sum + entries);
        }, ct).ConfigureAwait(false);
        JournalTelemetry.PublishBehind(this, behind);
    }
}
