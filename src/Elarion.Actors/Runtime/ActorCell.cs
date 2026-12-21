using System.Threading.Channels;
using Elarion.Abstractions.Dispatch;
using Elarion.Abstractions.Modules;
using Elarion.Abstractions.Pipeline;
using Elarion.Actors.Diagnostics;
using Elarion.Threading;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Elarion.Actors.Runtime;

/// <summary>
/// One activation: a mailbox (channel), the actor instance, its DI scope, and the processing loop.
/// Non-reentrant cells process one work item start-to-finish; reentrant cells run every message
/// segment on an exclusive scheduler so turns interleave but never run in parallel.
/// </summary>
/// <remarks>
/// Lifecycle: created inert (a losing <c>GetOrAdd</c> racer is discarded without side effects),
/// started once via <see cref="EnsureStarted"/> (activates instance + scope, then drains the
/// mailbox), closed by idle passivation (only when no work is pending), activation failure, or
/// shutdown. A closed cell rejects enqueues with <see langword="false"/> so the host retries
/// against a fresh activation.
/// </remarks>
internal sealed class ActorCell<TActor> : IActorActivation where TActor : class {
    private readonly Channel<ActorWorkItem<TActor>> _mailbox;
    private readonly string _actorName;
    private readonly string _keyText;
    private readonly Func<IServiceProvider, TActor> _activator;
    private readonly ActorOptions _options;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly TimeProvider _timeProvider;

    private readonly ILogger _logger;

    // Deliberately never disposed: it owns no timer, and disposing would race the shutdown
    // registration's Cancel call.
    private readonly CancellationTokenSource _stoppingCts;

    private readonly Action<ActorCell<TActor>> _onClosed;

    // Routes a snapshot-conflicted item back through the host once this cell has closed, so its
    // single transparent retry runs on a fresh activation that loaded the winning snapshot.
    private readonly Func<ActorWorkItem<TActor>, ValueTask> _reEnqueue;

    // The previous activation of this key when the host replaced a closed-but-still-deactivating
    // cell (its LifecycleCompletion); null for a key with no live predecessor. Awaited before this
    // activation constructs anything (Orleans-style serialized replacement).
    private readonly Task? _predecessorLifecycle;

    // Completed after the full lifecycle — OnDeactivateAsync, DI-scope disposal, and the host
    // forgetting the cell — so a successor can chain on it. Set before conflicted items re-enqueue:
    // the re-enqueue may block on the successor's bounded mailbox, which only drains once the
    // successor (waiting on this very task) activates.
    private readonly TaskCompletionSource _lifecycleCompleted = new(TaskCreationOptions.RunContinuationsAsynchronously);

    // Items that still owe a run on the fresh activation — turns that conflicted (their one retry)
    // and items that reached this activation after it went stale (their first run); drained after
    // _onClosed, in the order they got here. Guarded by its own lock only because reentrant
    // completions can race (rare path, no hot-path cost).
    private List<ActorWorkItem<TActor>>? _retryItems;

    // Mailbox coordination packed into one word so enqueue, completion, and idle passivation
    // synchronize with a single interlocked op instead of a shared lock (that lock was the hottest
    // contended frame on the actor call path). Bit 63 = closed; bits 0..62 = the pending count
    // (items reserved but not yet completed). Reserving a pending slot before the mailbox write and
    // re-checking closed under the same word is what stops the idle timer from closing the cell
    // underneath an in-flight enqueue — the invariant the old lock enforced.
    private const long ClosedFlag = long.MinValue;
    private const long PendingMask = long.MaxValue;
    private long _state;

    private int _started;

    // Set when a turn fails with ActorSnapshotConcurrencyException (ADR-0047), by the turn itself
    // before its caller can observe the outcome: the activation's in-memory state and ETag are stale.
    // From then on no turn starts here — every item that still reaches this activation moves, unrun,
    // to the next one — and the cell drain-closes once pending work reaches zero, so the next
    // activation reloads the latest snapshot (the Orleans deactivate-on-InconsistentState recovery).
    // Int for Interlocked; only the 0 → 1 transition logs.
    private int _snapshotConflicted;

    private Task? _loop;

    // Touched off-lock now: created on the pump thread before the loop, re-armed from
    // OnItemCompleted (a different thread under [Reentrant]), disposed after the loop drains. Timer
    // ops are thread-safe and a post-dispose Change/fire is a benign no-op, so volatile suffices.
    private volatile ITimer? _idleTimer;

    // Live stream enumerations retaining this activation (ADR-0052 refCount lifetime): while > 0 the
    // idle timer's fire is a no-op, and the release back to zero re-arms it. Only the IDLE path
    // consults this — snapshot-conflict passivation and shutdown are correctness paths and ignore it.
    private int _streamRetentions;

    private static bool IsClosed(long state) {
        return (state & ClosedFlag) != 0;
    }

    private static long Pending(long state) {
        return state & PendingMask;
    }

    internal ActorCell(
        string actorName,
        string keyText,
        Func<IServiceProvider, TActor> activator,
        ActorOptions options,
        IServiceScopeFactory scopeFactory,
        TimeProvider timeProvider,
        ILogger logger,
        CancellationTokenSource stoppingCts,
        Action<ActorCell<TActor>> onClosed,
        Func<ActorWorkItem<TActor>, ValueTask> reEnqueue,
        Task? predecessorLifecycle = null) {
        _actorName = actorName;
        _keyText = keyText;
        _activator = activator;
        _options = options;
        _scopeFactory = scopeFactory;
        _timeProvider = timeProvider;
        _logger = logger;
        _stoppingCts = stoppingCts;
        _onClosed = onClosed;
        _reEnqueue = reEnqueue;
        _predecessorLifecycle = predecessorLifecycle;
        _mailbox = options.MailboxCapacity is { } capacity
            ? Channel.CreateBounded<ActorWorkItem<TActor>>(new BoundedChannelOptions(capacity) {
                SingleReader = true,
                SingleWriter = false,
                AllowSynchronousContinuations = false,
                FullMode = BoundedChannelFullMode.Wait
            })
            : Channel.CreateUnbounded<ActorWorkItem<TActor>>(new UnboundedChannelOptions {
                SingleReader = true,
                SingleWriter = false,
                AllowSynchronousContinuations = false
            });
    }

    /// <summary>
    /// Completes once this activation's lifecycle has fully finished — the loop drained,
    /// <c>OnDeactivateAsync</c> ran, the DI scope was disposed, and the host forgot the cell. A
    /// replacement cell for the same key awaits this before beginning its own activation.
    /// </summary>
    internal Task LifecycleCompletion => _lifecycleCompleted.Task;

    internal void EnsureStarted() {
        // The loop lives as long as the activation and serves every later caller, so it must not keep the execution
        // context of the code that happened to reach the actor first: that code's activity, culture, the tenant a
        // schedule's job runs in, a durable object's call in progress or a value the application keeps in an AsyncLocal
        // would reach every later turn (spec 0086, FR-042). What a turn needs of its caller travels with the work item:
        // the caller's ActivityContext.
        if (Interlocked.Exchange(ref _started, 1) == 0)
            _loop = OwnFlow.Start(this, static cell => Task.Run(cell.RunAsync));
    }

    // Atomically increments the pending count unless the cell is closed. The closed check and the
    // increment happen on one word, so OnIdleTimerFired (which only closes when it observes zero
    // pending on that same word) can never race in between and passivate a cell that is about to
    // receive an item.
    private bool TryReservePending() {
        var state = Volatile.Read(ref _state);
        while (true) {
            if (IsClosed(state)) return false;

            var prev = Interlocked.CompareExchange(ref _state, state + 1, state);
            if (prev == state) return true;

            state = prev;
        }
    }

    private void Close() {
        Interlocked.Or(ref _state, ClosedFlag);
    }

    /// <summary>
    /// Enqueues a work item. Returns <see langword="false"/> when the cell has closed (the caller
    /// retries against a fresh cell); throws <see cref="ActorMailboxFullException"/> for a full
    /// fail-fast mailbox.
    /// </summary>
    internal async ValueTask<bool> TryEnqueueAsync(ActorWorkItem<TActor> item, CancellationToken cancellationToken) {
        // Reserve a pending slot (blocks passivation) unless the cell has already closed.
        if (!TryReservePending()) return false;

        ActorTelemetry.RecordEnqueued(_actorName);

        if (_mailbox.Writer.TryWrite(item)) return true;

        // TryWrite failed: bounded mailbox full, or the writer completed by shutdown.
        if (_options.MailboxFullMode == ActorMailboxFullMode.Fail) {
            OnItemCompleted();
            if (IsClosed(Volatile.Read(ref _state))) return false;

            throw new ActorMailboxFullException(
                $"Mailbox of actor '{_actorName}' ({_keyText}) is full (capacity {_options.MailboxCapacity}).");
        }

        // Bound the wait by the item's invocation token (call timeout + caller cancellation) so a
        // full Wait-mode mailbox behind a stuck turn cannot hang the facade call past its
        // CallTimeout — the exact scenario the deadlock backstop exists for. A cancelled WriteAsync
        // never writes, so a timed-out enqueue can never land in the mailbox and execute later.
        var waitToken = item.InvocationToken;
        if (!waitToken.CanBeCanceled) waitToken = cancellationToken;

        try {
            await _mailbox.Writer.WriteAsync(item, waitToken).ConfigureAwait(false);
            return true;
        }
        catch (ChannelClosedException) {
            OnItemCompleted();
            return false;
        }
        catch {
            OnItemCompleted();
            throw;
        }
    }

    internal async Task StopAsync(CancellationToken cancellationToken) {
        Close();
        _mailbox.Writer.TryComplete();
        var loop = _loop;
        if (loop is null) {
            // Never started: nothing was ever enqueued and no scope exists, so the lifecycle is
            // trivially complete (a successor chained on this cell must not wait for a loop that
            // will never run).
            _lifecycleCompleted.TrySetResult();
            return;
        }

        // Graceful drain: queued items still execute. When the host's shutdown token fires, the
        // stopping token cancels in-flight methods and remaining queued items complete as canceled.
        await using var registration = cancellationToken.UnsafeRegister(
            static state => ((ActorCell<TActor>)state!)._stoppingCts.Cancel(), this);
        await loop.ConfigureAwait(false);
    }

    private async Task RunAsync() {
        // Serialize activation replacement on the predecessor's drain (Orleans-style): when this
        // cell replaced a closed-but-still-deactivating activation of the same key, nothing here —
        // not even construction or the snapshot load — may begin until that lifecycle fully
        // completed. An exclusive resource released in OnDeactivateAsync would otherwise be
        // briefly double-held, and a last-chance flush there (ADR-0047) could race this
        // activation's snapshot load into a spurious conflict. Bounded so a hung
        // OnDeactivateAsync degrades to a warned overlap instead of bricking the key forever.
        if (_predecessorLifecycle is { IsCompleted: false } predecessor)
            try {
                await predecessor.WaitAsync(_options.DeactivationTimeout, _timeProvider).ConfigureAwait(false);
            }
            catch (TimeoutException) {
                _logger.LogWarning(
                    "The previous activation of actor {Actor} ({ActorKey}) did not finish deactivating "
                    + "within {DeactivationTimeout}; proceeding with the replacement activation anyway.",
                    _actorName, _keyText, _options.DeactivationTimeout);
            }

        var scope = _scopeFactory.CreateAsyncScope();
        // The whole activation runs as the code of the actor's module (ADR-0172): its activation, every turn and its
        // deactivation, so the SQL session of its scope takes on the module's database role when the host enforces
        // module boundaries. The loop starts on an empty execution context (EnsureStarted), which runs as no module's
        // code, so the activation enters its own.
        using var code = ModuleCode.EnterIfTracked(scope.ServiceProvider, typeof(TActor));
        // An actor runs for the application (ADR-0245, point 6): what its activation, turns and deactivation send in
        // process is the application's. The empty context the loop starts on is outside an application call, so the
        // activation begins its own; a reentrant turn runs on a task started inside this loop and keeps both.
        using var applicationCall = ApplicationCall.Begin();
        TActor instance;
        ActorStateTracker? states;
        try {
            instance = _activator(scope.ServiceProvider);
            // Load persisted snapshots (ADR-0047) before OnActivateAsync so the hook and the first
            // message both observe durable state; a load failure fails the activation like any
            // other activation error. The tracker is also each turn's snapshot-conflict provenance:
            // only a conflict raised by THIS activation's own state slots is transparently retried.
            states = scope.ServiceProvider.GetService<ActorStateTracker>();
            if (states is { HasStates: true }) await states.LoadAllAsync(_stoppingCts.Token).ConfigureAwait(false);

            if (instance is IActorLifecycle activating)
                await activating.OnActivateAsync(_stoppingCts.Token).ConfigureAwait(false);

            ActorTelemetry.RecordActivation(_actorName);
            _logger.LogDebug("Activated actor {Actor} ({ActorKey}).", _actorName, _keyText);
        }
        catch (Exception ex) {
            _logger.LogError(
                ex, "Activation of actor {Actor} ({ActorKey}) failed; failing queued calls.", _actorName, _keyText);
            ActorTelemetry.RecordActivationFailure(_actorName);
            await FailAllAsync(ex, scope).ConfigureAwait(false);
            return;
        }

        StartIdleTimer();
        try {
            if (_options.Reentrant)
                await RunReentrantAsync(instance, states).ConfigureAwait(false);
            else
                await RunSequentialAsync(instance, states).ConfigureAwait(false);
        }
        catch (Exception ex) {
            // The pump must never die leaving a live mailbox behind: close the cell and fail every
            // queued item so no caller hangs on a dead mailbox (new enqueues observe the closed
            // cell and retry against a fresh activation).
            _logger.LogError(
                ex, "Message pump of actor {Actor} ({ActorKey}) failed; failing queued calls.", _actorName, _keyText);
            FailPendingItems(ex);
        }
        finally {
            // The pending count is drained (writer completed, mailbox empty) and every
            // OnItemCompleted has run (sequential: same thread; reentrant: awaited via WhenAll), so
            // no concurrent Change can race this dispose.
            var timer = _idleTimer;
            _idleTimer = null;
            timer?.Dispose();

            try {
                if (instance is IActorLifecycle deactivating)
                    await deactivating.OnDeactivateAsync(CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex) {
                _logger.LogError(
                    ex, "OnDeactivateAsync of actor {Actor} ({ActorKey}) failed.", _actorName, _keyText);
            }

            await scope.DisposeAsync().ConfigureAwait(false);
            ActorTelemetry.RecordDeactivation(_actorName);
            _logger.LogDebug("Deactivated actor {Actor} ({ActorKey}).", _actorName, _keyText);
            _onClosed(this);
            // Signal BEFORE re-enqueueing conflicted items: the re-enqueue can block on a bounded
            // successor mailbox that only drains once the successor — chained on this very task —
            // activates.
            _lifecycleCompleted.TrySetResult();

            // After the host forgot this cell: conflicted turns (their single retry) and the items that
            // reached this activation after it went stale (their first run) re-enter the mailbox path
            // and land on a fresh activation that loads the winning snapshot.
            await ReEnqueueConflictedItemsAsync().ConfigureAwait(false);
        }
    }

    private async ValueTask ReEnqueueConflictedItemsAsync() {
        List<ActorWorkItem<TActor>>? items;
        lock (_mailbox) {
            items = _retryItems;
            _retryItems = null;
        }

        if (items is null) return;

        foreach (var item in items)
            try {
                await _reEnqueue(item).ConfigureAwait(false);
            }
            catch (Exception ex) {
                // System stopping or a fail-fast full mailbox: the caller gets the enqueue failure.
                item.TryFail(ex);
            }
    }

    private async Task RunSequentialAsync(TActor instance, ActorStateTracker? states) {
        await foreach (var item in _mailbox.Reader.ReadAllAsync().ConfigureAwait(false)) {
            OnTurnFinished(item, await RunTurnAsync(item, instance, states).ConfigureAwait(false));
            OnItemCompleted();
        }
    }

    // Checked where the turn would start (on the pump for a sequential cell, on the exclusive
    // scheduler for a reentrant one), not at dequeue: no turn that starts after a conflicting turn's
    // mark runs on the stale activation, whose state may hold the failed write's mutation (a dirty
    // read) and whose ETag, when the store did not move, would even let that mutation commit.
    private ValueTask<ActorTurnOutcome> RunTurnAsync(
        ActorWorkItem<TActor> item, TActor instance, ActorStateTracker? states) {
        return Volatile.Read(ref _snapshotConflicted) != 0
            ? ValueTask.FromResult(ActorTurnOutcome.NotRunOnStaleActivation)
            : item.RunAsync(instance, this, states, _stoppingCts.Token);
    }

    private async Task RunReentrantAsync(TActor instance, ActorStateTracker? states) {
        // Orleans-style turns: the initial segment of every message and each of its await
        // continuations run on the exclusive scheduler, so turns from different messages interleave
        // at await points but never execute in parallel.
        var schedulerPair = new ConcurrentExclusiveSchedulerPair();
        var inFlight = new List<Task>();
        await foreach (var item in _mailbox.Reader.ReadAllAsync().ConfigureAwait(false)) {
            var run = Task.Factory.StartNew(
                () => RunTurnAsync(item, instance, states).AsTask(),
                CancellationToken.None,
                TaskCreationOptions.DenyChildAttach,
                schedulerPair.ExclusiveScheduler).Unwrap();
            var currentItem = item;
            var tracked = run.ContinueWith(
                (task, state) => {
                    var cell = (ActorCell<TActor>)state!;
                    if (task.Status == TaskStatus.RanToCompletion)
                        cell.OnTurnFinished(currentItem, task.Result);
                    else
                        // A turn task must never fault (RunAsync has its own catch-all), but if a
                        // runtime bug slips through the caller must not hang on a lost turn and the
                        // fault must be observed (reading Exception prevents UnobservedTaskException).
                        currentItem.TryFail(
                            task.Exception?.GetBaseException() ?? new TaskCanceledException(task));

                    cell.OnItemCompleted();
                },
                this,
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
            inFlight.Add(tracked);
            if (inFlight.Count >= 64) inFlight.RemoveAll(static task => task.IsCompleted);
        }

        await Task.WhenAll(inFlight).ConfigureAwait(false);
        schedulerPair.Complete();
    }

    private async Task FailAllAsync(Exception exception, AsyncServiceScope scope) {
        FailPendingItems(exception);
        await scope.DisposeAsync().ConfigureAwait(false);
        _onClosed(this);
        _lifecycleCompleted.TrySetResult();
    }

    // Closes the cell and fails every queued item, so callers observe the failure instead of
    // hanging on a mailbox nobody reads anymore. In-flight Wait-mode enqueues observe the completed
    // writer (ChannelClosedException) and retry against a fresh activation.
    private void FailPendingItems(Exception exception) {
        Close();
        _mailbox.Writer.TryComplete();
        while (_mailbox.Reader.TryRead(out var item)) {
            item.TryFail(exception);
            ActorTelemetry.RecordDequeued(_actorName);
        }
    }

    private void StartIdleTimer() {
        if (_options.IdleTimeout is not { } idle) return;

        // Runs once on the pump thread before the loop reads, so this store precedes both the
        // re-arm reads in OnItemCompleted and the dispose in the loop's finally. A cell that closed
        // between the check and the create still gets its timer disposed by that finally.
        if (IsClosed(Volatile.Read(ref _state))) return;

        _idleTimer = _timeProvider.CreateTimer(
            static state => ((ActorCell<TActor>)state!).OnIdleTimerFired(),
            this,
            idle,
            Timeout.InfiniteTimeSpan);
    }

    private void OnIdleTimerFired() {
        // Live stream consumers pin the activation against IDLE passivation only. No re-arm here:
        // releasing the last retention re-arms the timer (and any new turn re-arms it via
        // OnItemCompleted). A retention acquired concurrently is safe either way — it is created
        // inside a turn, so Pending != 0 and TryCloseWhenIdle refuses.
        if (Volatile.Read(ref _streamRetentions) > 0) return;

        TryCloseWhenIdle();
    }

    IDisposable IActorActivation.Retain() {
        Interlocked.Increment(ref _streamRetentions);
        return new StreamRetention(this);
    }

    private void ReleaseStreamRetention() {
        if (Interlocked.Decrement(ref _streamRetentions) != 0) return;

        // Last consumer left: restart the idle window (refCount semantics — the activation lives
        // while watched, and becomes passivatable one idle timeout after the last watcher leaves).
        // With turns still pending, OnItemCompleted re-arms instead; on a closed cell this is the
        // documented benign post-dispose Change.
        var state = Volatile.Read(ref _state);
        if (!IsClosed(state) && Pending(state) == 0 && _options.IdleTimeout is { } idle)
            _idleTimer?.Change(idle, Timeout.InfiniteTimeSpan);
    }

    // No finalizer by design: an abandoned (never-disposed) retention pins the activation against
    // idle passivation for the rest of the process lifetime. ActorStreams ties every retention to
    // an enumeration's lifetime, so disposing enumerators is the consumer's obligation.
    private sealed class StreamRetention(ActorCell<TActor> cell) : IDisposable {
        private int _disposed;

        public void Dispose() {
            if (Interlocked.Exchange(ref _disposed, 1) == 0) cell.ReleaseStreamRetention();
        }
    }

    // Closes the cell iff nothing is pending — the shared invariant of idle passivation and
    // snapshot-conflict passivation: closing only at zero pending means the mailbox is empty and no
    // enqueue is in flight, so the replacement activation the host creates can never process a
    // message concurrently with this one.
    private void TryCloseWhenIdle() {
        var state = Volatile.Read(ref _state);
        while (true) {
            if (IsClosed(state) || Pending(state) != 0)
                // Still busy or already closing: re-attempted when pending drops back to zero.
                return;

            var prev = Interlocked.CompareExchange(ref _state, state | ClosedFlag, state);
            if (prev == state) break;

            state = prev;
        }

        // The loop drains (the mailbox is empty), deactivates, and removes the cell from the host.
        _mailbox.Writer.TryComplete();
    }

    void IActorActivation.MarkSnapshotConflicted() {
        if (Interlocked.Exchange(ref _snapshotConflicted, 1) == 0)
            _logger.LogWarning(
                "Actor {Actor} ({ActorKey}) hit a snapshot concurrency conflict; passivating this "
                + "activation; the conflicted turn's retry and every later call run on a fresh one that "
                + "reloads the latest snapshot.",
                _actorName, _keyText);
    }

    private void OnTurnFinished(ActorWorkItem<TActor> item, ActorTurnOutcome outcome) {
        if (outcome == ActorTurnOutcome.Completed) return;

        // SnapshotConflictRetry or NotRunOnStaleActivation: the item runs on the fresh activation.
        lock (_mailbox) {
            (_retryItems ??= []).Add(item);
        }
    }

    private void OnItemCompleted() {
        // Pending is >= 1 here (an item was reserved), so decrementing the word never borrows into
        // the closed bit. On the transition back to zero pending: a snapshot-conflicted activation
        // passivates immediately (its state/ETag are stale — ADR-0047), otherwise the idle timer
        // re-arms.
        var state = Interlocked.Decrement(ref _state);
        if (Pending(state) == 0 && !IsClosed(state)) {
            if (Volatile.Read(ref _snapshotConflicted) != 0)
                TryCloseWhenIdle();
            else if (_options.IdleTimeout is { } idle) _idleTimer?.Change(idle, Timeout.InfiniteTimeSpan);
        }

        ActorTelemetry.RecordDequeued(_actorName);
    }
}
