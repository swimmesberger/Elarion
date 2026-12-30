using System.Collections.Concurrent;
using System.Diagnostics;
using Elarion.Abstractions.Coordination;
using Elarion.Abstractions.MultiTenancy;
using Elarion.Abstractions.Pipeline;
using Elarion.Abstractions.Queues;
using Elarion.Abstractions.Stores;
using Elarion.Sql;
using Elarion.StoreLoop;
using Elarion.WorkerStores;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Elarion.Queues;

/// <summary>
/// Runs the messages of every queue on this node (ADR-0275), in every store the node serves. It claims what is due for a
/// free place, sends it to its handler, and ends it in the handler's transaction; a lease per store tells the other nodes
/// that it lives.
/// </summary>
internal sealed class QueueWorker : BackgroundService, IHostedLifecycleService {
    // A full node asks again what is due after this long; until then it goes on with the queues it knows to have more.
    private static readonly TimeSpan DueIsFresh = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan WaitingRefresh = TimeSpan.FromSeconds(15);
    private static readonly Woken Everything = new(true, null);

    private readonly IServiceScopeFactory _scopes;
    private readonly QueueCatalog _catalog;
    private readonly IOptionsMonitor<QueuesOptions> _options;
    private readonly TimeProvider _time;
    private readonly QueueDatabase _database;
    private readonly QueueWakeUp _wakeUp;
    private readonly QueueHints _hints;
    private readonly ILogger<QueueWorker> _logger;
    private readonly IStoreLoop? _storeLoop;
    private readonly IServiceScopeFactory? _ownStore;
    private readonly IConcurrencyFailureClassifier[] _classifiers;
    private readonly WorkerRoles _roles;
    private readonly NodePlaces _places = new();
    private readonly ConcurrentDictionary<string, QueueStoreWorker> _stores = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<long, Task> _running = new();
    // The loop across stores visits several at once, and they share the node's places.
    private readonly SemaphoreSlim _polling = new(1, 1);
    private readonly CancellationTokenSource _crash = new();
    private CancellationTokenSource _stopping = new();
    private Task? _ending;
    private QueueRunner _runner;
    private long _runs;

    public QueueWorker(IServiceScopeFactory scopes, QueueCatalog catalog, IOptionsMonitor<QueuesOptions> options, TimeProvider time,
        QueueDatabase database, QueueWakeUp wakeUp, QueueHints hints, ILogger<QueueWorker> logger,
        IEnumerable<IConcurrencyFailureClassifier> classifiers, IStoreLoop? storeLoop = null, IRoleLeaseRegistry? roles = null,
        QueuesOwnStoreTables? ownTables = null) {
        _scopes = scopes;
        _catalog = catalog;
        _options = options;
        _time = time;
        _database = database;
        _wakeUp = wakeUp;
        _hints = hints;
        _logger = logger;
        _storeLoop = storeLoop;
        // A host that added the queues before its stores has no tables there, and every send to them says so.
        _ownStore = ownTables is null ? null : storeLoop?.OwnStore;
        _classifiers = [.. classifiers];
        _roles = new WorkerRoles(roles);
        _runner = new QueueRunner(_roles, options, logger, _stopping.Token);
    }

    /// <summary>How often this node looked into each store, for the tests that nothing more starts.</summary>
    internal IReadOnlyDictionary<string, int> PollsByStore =>
        _stores.ToDictionary(static store => store.Key, static store => store.Value.Polls, StringComparer.Ordinal);

    /// <summary>How often this node looked into its stores.</summary>
    internal int Polls => _stores.Values.Sum(static store => store.Polls);

    /// <summary>How often it was the turn of its stores, whether this node looked or rested, for the tests that it rests.</summary>
    internal int Turns => _stores.Values.Sum(static store => store.Turns);

    /// <summary>Whether this node rests in each of its stores (ADR-0322).</summary>
    internal bool Rests => !_stores.IsEmpty && _stores.Values.All(static store => store.Rests);

    /// <summary>How many calls run here.</summary>
    internal int RunningCount => _running.Count;

    /// <summary>The ids this node is registered under, by store.</summary>
    internal IReadOnlyDictionary<string, Guid> WorkerIds =>
        _stores.Where(static store => store.Value.IsRegistered)
            .ToDictionary(static store => store.Key, static store => store.Value.Lease.Id, StringComparer.Ordinal);

    /// <summary>Looks into every store once, for a test of a worker it did not start.</summary>
    internal Task PollOnceAsync(CancellationToken ct) => EveryStoreAsync((scopes, token) => PollAsync(scopes, Everything, token), ct);

    /// <summary>Whether a due message of the queue and the role would start here now.</summary>
    internal bool CanStart(string queue, string? role) {
        return _roles.MayRun(role) && _catalog.Queue(queue) is { } known && RoomOf(known, _options.CurrentValue) > 0;
    }

    /// <summary>Stops the message when it runs here.</summary>
    internal bool Cancel(string store, Guid message) {
        return _stores.TryGetValue(store, out var worker) && worker.Cancel(message);
    }

    internal void OrderMissed(string store) {
        if (_stores.TryGetValue(store, out var worker)) worker.OrderMissed();
    }

    /// <summary>A message of the store will be due, or over, at these times. A store it does not serve yet is looked into first.</summary>
    internal void Coming(string store, DateTimeOffset? due, DateTimeOffset? over) {
        if (!_stores.TryGetValue(store, out var worker)) return;

        if (due is { } starts) worker.NextDue.At(starts);
        if (over is { } ends) worker.NextOver.At(ends);
    }

    /// <inheritdoc />
    public override Task StartAsync(CancellationToken cancellationToken) {
        // Asked here and not by the registration, which does not know what the host or its configuration says later.
        if (!_options.CurrentValue.RunWorker) return Task.CompletedTask;

        // Afresh, so a host that stopped can start again.
        _stopping = new CancellationTokenSource();
        _ending = null;
        _runner = new QueueRunner(_roles, _options, _logger, _stopping.Token);
        _stores.Clear();
        WarnOfUndeclared();
        return base.StartAsync(cancellationToken);
    }

    // Specs 0084 and 0093: a priority or a weight of a queue nothing consumes orders nothing, which a misspelt name in the
    // configuration would leave unnoticed. A limit of such a queue is left alone: another node may consume it.
    private void WarnOfUndeclared() {
        var undeclared = _options.CurrentValue.ByName
            .Where(queue => (queue.Value.Priority != 0 || queue.Value.Weight != QueueOptions.DefaultWeight) && _catalog.Queue(queue.Key) is null)
            .Select(static queue => $"'{queue.Key}'")
            .Order(StringComparer.Ordinal)
            .ToList();
        if (undeclared.Count > 0)
            _logger.LogWarning(
                "The configuration gives the queues {Queues} a priority or a weight (Elarion:Queues:ByName:{{name}}), but nothing in this "
                + "application consumes them, so it orders nothing. The consumed queues are {Consumed}.",
                string.Join(", ", undeclared),
                string.Join(", ", _catalog.Queues.Select(static queue => $"'{queue.Name}'").Order(StringComparer.Ordinal)));
    }

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken) {
        // Without a handler too, when a consumer outside takes messages: what is over has to end on some node.
        if (_catalog.Names.Count == 0 && _catalog.OutsideNames.Count == 0) return;

        using var loop = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken, _crash.Token);
        _wakeUp.Worker = this;
        var listening = _hints.Listen(this);
        try {
            await LoopAsync(loop.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (loop.IsCancellationRequested) {
            // The host stops; StopAsync waits for the runs.
        }
        catch (Exception ex) when (loop.IsCancellationRequested) {
            // The same, whatever the database makes of that. The host would throw it from its stop.
            _logger.LogDebug(ex, "The queue's worker failed while the host stopped.");
        }
        finally {
            if (ReferenceEquals(_wakeUp.Worker, this)) _wakeUp.Worker = null;
            foreach (var channel in listening) await channel.DisposeAsync().ConfigureAwait(false);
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
    /// Claims nothing more, lets the running handlers go on for <see cref="QueuesOptions.ShutdownGrace"/>, then cancels them;
    /// what they did not end goes back with its attempt.
    /// </summary>
    public override async Task StopAsync(CancellationToken cancellationToken) {
        await (_ending ?? EndRunsAsync(cancellationToken)).ConfigureAwait(false);
        QueueTelemetry.ForgetWaiting(this);
        foreach (var store in _stores.Values)
            try {
                await store.UnregisterAsync().ConfigureAwait(false);
            }
            catch (Exception ex) {
                _logger.LogDebug(ex, "The queue worker could not remove its registration; its lease ends instead.");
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
    /// Stops this process as a crash would: no further claim, renewal or end of a message. A running handler may still
    /// finish; what it writes in its own transactions commits. For tests of the takeover.
    /// </summary>
    internal void Crash() {
        _crash.Cancel();
        foreach (var store in _stores.Values) store.Crash();
    }

    // ---- The loop ---------------------------------------------------------------------------------

    private async Task LoopAsync(CancellationToken ct) {
        var woken = Everything;
        var counted = 0L;
        while (true) {
            ct.ThrowIfCancellationRequested();
            try {
                if (woken.Stores is not { } named || named.Any(store => !_stores.ContainsKey(store)))
                    await EveryStoreAsync((scopes, token) => PollAsync(scopes, woken, token), ct).ConfigureAwait(false);
                else
                    foreach (var store in named)
                        await PollAsync(_stores[store].Scopes, woken, ct).ConfigureAwait(false);

                if (QueueTelemetry.WaitingObserved && (counted == 0 || Stopwatch.GetElapsedTime(counted) > WaitingRefresh)) {
                    counted = Stopwatch.GetTimestamp();
                    await CountWaitingAsync(ct).ConfigureAwait(false);
                }
            }
            catch (Exception ex) when (!ct.IsCancellationRequested) {
                _logger.LogError(ex, "The queue could not claim messages; it tries again at the next poll.");
                // The round may have ended before the turn of a store that was told to look.
                foreach (var store in _stores.Values) store.NextDue.Now();
            }

            woken = await _wakeUp.WaitAsync(_options.CurrentValue.PollingInterval, ct).ConfigureAwait(false);
        }
    }

    // In each tenant's store and the application's own, or once on one database.
    private async Task EveryStoreAsync(Func<IServiceScopeFactory, CancellationToken, Task> work, CancellationToken ct) {
        await EveryStore.RunAsync(_storeLoop, _scopes, work, _logger, "The queue's claim", ct).ConfigureAwait(false);
        if (_ownStore is not null) await work(_ownStore, ct).ConfigureAwait(false);
    }

    private async Task<QueueStoreWorker> StoreAsync(IServiceScopeFactory scopes, CancellationToken ct) {
        var key = "";
        if (_storeLoop is not null) {
            await using var inside = scopes.CreateAsyncScope();
            key = inside.ServiceProvider.GetService<ITenantContext>()?.TenantId ?? "";
        }

        if (_stores.TryGetValue(key, out var known)) return known;

        await using var scope = scopes.CreateAsyncScope();
        var dialect = await _database.DialectAsync(scope.ServiceProvider.GetRequiredService<ISqlSession>(), ct).ConfigureAwait(false);
        var tables = _storeLoop is not null && key.Length == 0 ? QueueTables.Own : QueueTables.Default;
        return _stores.GetOrAdd(key, new QueueStoreWorker(key, scopes, dialect, tables, _catalog, _options, _time, _hints, _logger,
            _classifiers));
    }

    private async Task PollAsync(IServiceScopeFactory scopes, Woken woken, CancellationToken ct) {
        await _polling.WaitAsync(ct).ConfigureAwait(false);
        QueueStoreWorker? store = null;
        try {
            store = await StoreAsync(scopes, ct).ConfigureAwait(false);
            await store.RegisterAsync(ct).ConfigureAwait(false);
            store.Turns++;
            if (store.Yields) return;
            if (!woken.Tells(store.Key) && !store.IsTimeToLook(OpenQueues(_options.CurrentValue), _roles.Held())) return;

            await store.FreeMissedAsync().ConfigureAwait(false);
            await StartDueAsync(store, ct).ConfigureAwait(false);
            store.Polls++;
        }
        catch (Exception ex) when (StoreDialect.IsBusy(ex, _classifiers)) {
            _logger.LogDebug(ex, "The queue's claim waited for a busy database.");
        }
        catch {
            // It was this store's turn, and what the worker was told is used up.
            store?.NextDue.Now();
            throw;
        }
        finally {
            _polling.Release();
        }
    }

    private async Task StartDueAsync(QueueStoreWorker store, CancellationToken ct) {
        var options = _options.CurrentValue;
        var roles = _roles.Held();
        if (await DueAsync(store, options, roles, ct).ConfigureAwait(false) is not { } due) return;

        while (due.Count > 0 && !store.Yields) {
            var rooms = _catalog.Queues.Select(queue => RankOf(queue, options)).ToArray();
            var shared = rooms.Where(room => _catalog.Queue(room.Queue)!.OwnPlaces is null).ToArray();
            var plan = Plan(store.Shares.Begin(shared), due, options);
            foreach (var room in rooms.Except(shared))
                if (room.Room > 0 && due.ContainsKey(room.Queue)) plan[room.Queue] = room.Room;
            if (plan.Count == 0) break;

            var started = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var (name, places) in plan) {
                var (calls, left) = await StartAsync(store, _catalog.Queue(name)!, due[name], places, roles, ct).ConfigureAwait(false);
                if (calls > 0) started[name] = calls;
                if (left is null) due.Remove(name);
                else due[name] = left;
            }

            Keep(store.Shares, shared, due, started);
        }

        store.Left = ([.. due.Values], store.Left.AskedAt);
    }

    // What a full node left due is taken as due for a moment, unless a queue of a higher priority could have got something.
    // Null when no queue has room: what it left due still is.
    private async Task<Dictionary<string, DueQueue>?> DueAsync(QueueStoreWorker store, QueuesOptions options, IReadOnlyCollection<string> roles,
        CancellationToken ct) {
        var open = OpenQueues(options);
        if (open.Length == 0) {
            // What it was told is looked at as soon as a queue has room.
            store.NextDue.Now();
            return null;
        }

        var (left, askedAt) = store.Left;
        if (left.Count > 0 && Stopwatch.GetElapsedTime(askedAt) < DueIsFresh) {
            var highest = left.Max(queue => PriorityOf(queue.Queue, options));
            if (open.All(queue => PriorityOf(queue, options) <= highest)) {
                store.NextDue.Now();
                return left.ToDictionary(static queue => queue.Queue, StringComparer.Ordinal);
            }
        }

        askedAt = Stopwatch.GetTimestamp();
        var due = await store.DueAsync(open, roles, ct).ConfigureAwait(false);
        store.Left = (due, askedAt);
        return due.ToDictionary(static queue => queue.Queue, StringComparer.Ordinal);
    }

    // The places each queue gets if it has a message for every one.
    private Dictionary<string, int> Plan(QueueShares.Turns turns, Dictionary<string, DueQueue> due, QueuesOptions options) {
        var plan = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var free = options.MaxConcurrency - _places.Shared; free > 0 && turns.Next() is { } next;) {
            var planned = plan.GetValueOrDefault(next.Queue);
            if (planned >= next.Room || !due.ContainsKey(next.Queue)) turns.PassOver(next.Queue);
            else {
                plan[next.Queue] = planned + 1;
                turns.Started(next.Queue);
                free--;
            }
        }

        return plan;
    }

    // The turns again, with what really started, since a queue may have had less than its places.
    private static void Keep(QueueShares shares, QueueRoom[] rooms, Dictionary<string, DueQueue> due, Dictionary<string, int> started) {
        var turns = shares.Begin(rooms);
        while (turns.Next() is { } next) {
            var calls = started.GetValueOrDefault(next.Queue);
            if (calls > 0) {
                started[next.Queue] = calls - 1;
                turns.Started(next.Queue);
            }
            else if (due.ContainsKey(next.Queue) && next.Room > 0 && started.Values.All(static left => left == 0)) break; // It has more, but no place.
            else turns.PassOver(next.Queue);
        }

        shares.Keep(turns);
    }

    // The calls it started, and what may still be due in the queue, or null when nothing is.
    private async Task<(int Calls, DueQueue? Left)> StartAsync(QueueStoreWorker store, QueueCatalog.Consumed queue, DueQueue due, int places,
        IReadOnlyCollection<string> roles, CancellationToken ct) {
        var calls = 0;
        // Lost with its worker twice: one at a time, so it is the one that is found when it happens again.
        if (due.Alone && Interlocked.CompareExchange(ref store.AloneRunning, 1, 0) == 0) {
            var (alone, _, lease) = await store.ClaimAsync(queue, Losses.More, 1, 1, roles, ct).ConfigureAwait(false);
            if (alone.Count == 0) Volatile.Write(ref store.AloneRunning, 0);
            else {
                Start(store, lease, queue, alone, true);
                calls++;
            }
        }

        // Lost once: each in a call of its own, as many at once as there are places.
        var suspectsLeft = due.Suspect;
        if (due.Suspect && calls < places) {
            var (suspects, more, lease) = await store.ClaimAsync(queue, Losses.One, places - calls, 1, roles, ct).ConfigureAwait(false);
            foreach (var suspect in suspects) Start(store, lease, queue, [suspect], false);
            calls += suspects.Count;
            suspectsLeft = more;
        }

        var freshLeft = due.Fresh;
        if (due.Fresh && calls < places) {
            var (fresh, more, lease) = await store.ClaimAsync(queue, Losses.None, places - calls, queue.BatchSize, roles, ct).ConfigureAwait(false);
            foreach (var batch in fresh.Chunk(queue.BatchSize)) {
                Start(store, lease, queue, batch, false);
                calls++;
            }

            freshLeft = more;
        }

        return (calls, suspectsLeft || freshLeft ? due with { Alone = false, Suspect = suspectsLeft, Fresh = freshLeft } : null);
    }

    private void Start(QueueStoreWorker store, WorkerLease lease, QueueCatalog.Consumed queue, IReadOnlyList<MessageRow> messages, bool alone) {
        var run = Interlocked.Increment(ref _runs);
        _places.Take(queue);
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _running[run] = done.Task;
        // The loop's own flow does not travel into the handlers.
        ThreadPool.UnsafeQueueUserWorkItem(
            static state => _ = state.Worker.RunAsync(state.Store, state.Lease, state.Queue, state.Messages, state.Alone, state.Run, state.Done),
            (Worker: this, Store: store, Lease: lease, Queue: queue, Messages: messages, Alone: alone, Run: run, Done: done), false);
    }

    private async Task RunAsync(QueueStoreWorker store, WorkerLease lease, QueueCatalog.Consumed queue, IReadOnlyList<MessageRow> messages,
        bool alone, long run, TaskCompletionSource done) {
        try {
            await _runner.RunAsync(store, lease, _catalog.Find(messages[0].Name)!, messages).ConfigureAwait(false);
        }
        finally {
            if (alone) Volatile.Write(ref store.AloneRunning, 0);
            var wasFull = _places.Shared >= _options.CurrentValue.MaxConcurrency;
            _places.Free(queue);
            _running.TryRemove(run, out _);
            // The end may have freed the next message of a key; the place of a full node may serve any store.
            if (wasFull && _stores.Count > 1) _wakeUp.SignalAll();
            else _wakeUp.Signal(store.Key);
            done.SetResult();
        }
    }

    // ---- Places -----------------------------------------------------------------------------------

    private string[] OpenQueues(QueuesOptions options) {
        return [.. _catalog.Queues.Where(queue => RoomOf(queue, options) > 0).Select(static queue => queue.Name)];
    }

    private int RoomOf(QueueCatalog.Consumed queue, QueuesOptions options) {
        var perNode = options.ByName.TryGetValue(queue.Name, out var limits) ? limits.PerNode : null;
        var left = (perNode ?? queue.OwnPlaces ?? int.MaxValue) - _places.Of(queue.Name);
        return Math.Max(0, queue.OwnPlaces is null ? Math.Min(left, options.MaxConcurrency - _places.Shared) : left);
    }

    private QueueRoom RankOf(QueueCatalog.Consumed queue, QueuesOptions options) {
        options.ByName.TryGetValue(queue.Name, out var set);
        return new QueueRoom(queue.Name, RoomOf(queue, options), set?.Priority ?? 0, set?.Weight ?? QueueOptions.DefaultWeight);
    }

    internal static int PriorityOf(string queue, QueuesOptions options) {
        return options.ByName.TryGetValue(queue, out var set) ? set.Priority : 0;
    }

    private async Task CountWaitingAsync(CancellationToken ct) {
        var waiting = new ConcurrentDictionary<string, long>(StringComparer.Ordinal);
        foreach (var queue in _catalog.Queues.Select(static queue => queue.Name).Concat(_catalog.OutsideQueues)) waiting[queue] = 0;
        await EveryStoreAsync(async (scopes, token) => {
            var store = await StoreAsync(scopes, token).ConfigureAwait(false);
            foreach (var count in await store.CountWaitingAsync(token).ConfigureAwait(false))
                waiting.AddOrUpdate(count.Queue, count.Messages, (_, sum) => sum + count.Messages);
        }, ct).ConfigureAwait(false);
        QueueTelemetry.PublishWaiting(this, waiting);
    }

    /// <summary>One look for lost workers in every store, for the tests.</summary>
    internal Task TakeOverAsync() {
        return EveryStoreAsync(async (scopes, ct) => await (await StoreAsync(scopes, ct).ConfigureAwait(false)).TakeOverAsync().ConfigureAwait(false),
            CancellationToken.None);
    }

    /// <summary>One look for what is over in every store, for the tests.</summary>
    internal Task EndOverAsync() {
        return EveryStoreAsync(async (scopes, ct) => await (await StoreAsync(scopes, ct).ConfigureAwait(false)).EndOverAsync().ConfigureAwait(false),
            CancellationToken.None);
    }
}

/// <summary>The calls that run on this node, by queue and in the places the queues share.</summary>
internal sealed class NodePlaces {
    private readonly ConcurrentDictionary<string, int> _byQueue = new(StringComparer.Ordinal);
    private int _shared;

    public int Shared => Volatile.Read(ref _shared);

    public int Of(string queue) {
        return _byQueue.GetValueOrDefault(queue);
    }

    public void Take(QueueCatalog.Consumed queue) {
        _byQueue.AddOrUpdate(queue.Name, 1, static (_, calls) => calls + 1);
        if (queue.OwnPlaces is null) Interlocked.Increment(ref _shared);
    }

    public void Free(QueueCatalog.Consumed queue) {
        _byQueue.AddOrUpdate(queue.Name, 0, static (_, calls) => calls - 1);
        if (queue.OwnPlaces is null) Interlocked.Decrement(ref _shared);
    }
}
