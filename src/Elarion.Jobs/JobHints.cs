using System.Collections.Concurrent;
using System.Data.Common;
using Elarion.Sql;
using Microsoft.Extensions.Options;

namespace Elarion.Jobs;

/// <summary>
/// Wakes this node's worker: after an enqueue committed, a run ended and freed a place, or a hint of another node arrived
/// (spec 0073). A wake-up from this node looks into every store; a hint looks into the store it names only.
/// </summary>
internal sealed class JobWakeUp {
    private readonly SemaphoreSlim _signal = new(0, 1);
    private readonly ConcurrentDictionary<string, byte> _stores = new(StringComparer.Ordinal);
    private int _everyStore;
    private int _orderMisses;
    private volatile JobWorker? _worker;

    /// <summary>The worker whose loop runs on this node, or <see langword="null"/> while none does.</summary>
    public JobWorker? Worker {
        get => _worker;
        set => _worker = value;
    }

    /// <summary>
    /// How often a transaction of this node that may have left the first job of an ordered key blocked committed
    /// (<see cref="JobOrder"/>): a poll that finds the number changed frees such jobs first.
    /// </summary>
    public int OrderMisses => Volatile.Read(ref _orderMisses);

    /// <summary>Such a transaction committed; the caller wakes the worker too.</summary>
    public void OrderMissed() {
        Interlocked.Increment(ref _orderMisses);
    }

    /// <summary>Wakes the worker to look into every store.</summary>
    public void Signal() {
        Volatile.Write(ref _everyStore, 1);
        Release();
    }

    /// <summary>Wakes the worker to look into the store <paramref name="store"/> (its tenant, empty on one database).</summary>
    public void SignalStore(string store) {
        _stores.TryAdd(store, 0);
        Release();
    }

    /// <summary>
    /// Waits for a wake-up or <paramref name="timeout"/>, and answers the stores to look into: <see langword="null"/> for
    /// every store (the polling interval passed, or this node woke it), or the stores hints named.
    /// </summary>
    public async Task<IReadOnlyCollection<string>?> WaitAsync(TimeSpan timeout, CancellationToken ct) {
        var woken = await _signal.WaitAsync(timeout, ct).ConfigureAwait(false);
        var everyStore = Interlocked.Exchange(ref _everyStore, 0) == 1;
        List<string>? stores = null;
        foreach (var store in _stores.Keys)
            if (_stores.TryRemove(store, out _))
                (stores ??= []).Add(store);

        // A wake-up whose flag an earlier round took looks everywhere too: it is one poll more, never one less.
        return !woken || everyStore || stores is null ? null : stores;
    }

    private void Release() {
        if (_signal.CurrentCount != 0) return;

        try {
            _signal.Release();
        }
        catch (SemaphoreFullException) {
            // Another wake-up got in first; one is enough.
        }
    }
}

/// <summary>
/// What a commit of a due job does on this node (spec 0073, FR-010): wakes its own worker, and, when that worker cannot
/// start the job, sends a hint that wakes the workers of the other nodes (ADR-0225, point 4).
/// </summary>
/// <remarks>
/// <para>
/// A hint is sent only when it is needed: the job is due at the commit, the hints are on
/// (<see cref="JobsOptions.WakeOtherNodes"/>), the database has them (<see cref="ISqlHints"/>, PostgreSQL), and this
/// node's worker does not run or has no free place for the job's queue. A node whose own worker takes the job sends
/// nothing, so ten nodes do not all wake for every job and queue at the claim's lock.
/// </para>
/// <para>
/// The hint names the store and the queue (<c>{store}/{queue}</c>, the store empty on one database), so a woken worker
/// looks into that store only, and a node without a free place for the queue stays asleep. It is handed to
/// <see cref="ISqlHints.Send"/>, which never makes the caller wait.
/// </para>
/// </remarks>
internal sealed class JobHints(JobWakeUp wakeUp, IOptionsMonitor<JobsOptions> options, TimeProvider time,
    ISqlHints? hints = null) {
    /// <summary>The channel of the job hints.</summary>
    public const string Channel = "elarion_jobs";

    private long _sent;

    /// <summary>How many hints this node handed to the database's hints, for the tests that count them.</summary>
    internal long Sent => Interlocked.Read(ref _sent);

    /// <summary>
    /// A job of <paramref name="queue"/> in <paramref name="store"/> that waits until <paramref name="due"/> committed:
    /// wakes this node's worker, and the other nodes' when this one cannot start it, also because it does not hold the
    /// job's <paramref name="role"/> (spec 0104).
    /// </summary>
    public void Committed(string store, string queue, DateTimeOffset due, string? role = null) {
        wakeUp.Signal();
        if (hints is null || due > time.GetUtcNow() || !options.CurrentValue.WakeOtherNodes) return;

        if (wakeUp.Worker is { } worker && worker.CanStart(queue, role)) return;

        hints.Send(Channel, Name(store, queue));
        Interlocked.Increment(ref _sent);
    }

    /// <summary>
    /// A transaction that may have left the first job of an ordered key blocked committed (<see cref="JobOrder"/>): this
    /// node's worker looks for one.
    /// </summary>
    public void OrderMissed() {
        wakeUp.OrderMissed();
        wakeUp.Signal();
    }

    /// <summary>
    /// The queue <paramref name="queue"/> of <paramref name="store"/> was resumed (spec 0082): its due jobs may start now.
    /// Wakes this node's worker for the store, and the other nodes' always, where hints are on: a paused queue gathers due
    /// jobs, more than one node may have room for. A lost hint costs a poll.
    /// </summary>
    public void Resumed(string store, string queue) {
        wakeUp.SignalStore(store);
        if (hints is null || !options.CurrentValue.WakeOtherNodes) return;

        hints.Send(Channel, Name(store, queue));
        Interlocked.Increment(ref _sent);
    }

    /// <summary>The name of a hint: the store, then the queue.</summary>
    public static string Name(string store, string queue) {
        return store + "/" + queue;
    }

    /// <summary>Reads a hint's name; a tenant id never holds a slash, so the first one ends the store.</summary>
    public static bool TryRead(string name, out string store, out string queue) {
        var slash = name.IndexOf('/', StringComparison.Ordinal);
        if (slash < 0 || slash == name.Length - 1) {
            store = queue = "";
            return false;
        }

        store = name[..slash];
        queue = name[(slash + 1)..];
        return true;
    }
}

/// <summary>
/// The jobs a scope's transaction enqueued, told to <see cref="JobHints"/> once it committed and forgotten when it rolled
/// back, also back to a savepoint (spec 0073: a rollback wakes nobody). The changes of jobs the transaction made go to the
/// <see cref="JobChangeFeed"/> the same way (spec 0082, FR-028): a change that rolled back is never published. It follows
/// the session's transaction as a participant, so it works for a handler's unit of work and for one a caller began alike.
/// </summary>
internal sealed class JobsCommitted(JobHints hints, JobChangeFeed? changes = null) : ISqlSessionParticipant {
    private readonly List<(string Store, string Queue, DateTimeOffset Due, string? Role)> _buffer = [];
    private readonly List<JobChange> _changes = [];

    // The lengths of both buffers when each known savepoint was created, oldest first.
    private readonly List<(string Name, int Mark, int ChangeMark)> _savepoints = [];
    private bool _enlisted;
    // Kept over a rollback to a savepoint: a look too many costs one statement.
    private bool _orderMissed;

    /// <summary>Holds a job until the transaction ends, enlisting in it first.</summary>
    public void Add(ISqlSessionEnlistment enlistment, string store, string queue, DateTimeOffset due,
        string? role = null) {
        Enlist(enlistment);
        _buffer.Add((store, queue, due, role));
    }

    /// <summary>Tells the worker of an <see cref="JobHints.OrderMissed"/> once the transaction committed.</summary>
    public void AddOrderMiss(ISqlSessionEnlistment enlistment) {
        Enlist(enlistment);
        _orderMissed = true;
    }

    /// <summary>Holds a change of a job until the transaction ends, enlisting in it first.</summary>
    public void AddChange(ISqlSessionEnlistment enlistment, JobChange change) {
        Enlist(enlistment);
        _changes.Add(change);
    }

    /// <inheritdoc />
    public void Join(DbTransaction transaction) {
        Discard();
    }

    /// <inheritdoc />
    public ValueTask FlushAsync(CancellationToken cancellationToken) {
        return ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    public ValueTask LeaveAsync(bool committed, CancellationToken cancellationToken) {
        var told = committed ? _buffer.ToArray() : [];
        var orderMissed = committed && _orderMissed;
        var changed = committed && changes is not null ? _changes.ToArray() : [];
        Discard();
        if (orderMissed) hints.OrderMissed();
        foreach (var (store, queue, due, role) in told) hints.Committed(store, queue, due, role);
        foreach (var change in changed) changes!.Changed(change);
        return ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    public ValueTask SavepointAsync(SqlSavepointAction action, string name, CancellationToken cancellationToken) {
        var index = _savepoints.FindLastIndex(savepoint => string.Equals(savepoint.Name, name, StringComparison.Ordinal));
        switch (action) {
            case SqlSavepointAction.Created:
                _savepoints.Add((name, _buffer.Count, _changes.Count));
                break;
            case SqlSavepointAction.RolledBackTo:
                // A savepoint created before this enlisted: everything held is after it.
                var (mark, changeMark) = index < 0 ? (0, 0) : (_savepoints[index].Mark, _savepoints[index].ChangeMark);
                if (mark < _buffer.Count) _buffer.RemoveRange(mark, _buffer.Count - mark);
                if (changeMark < _changes.Count) _changes.RemoveRange(changeMark, _changes.Count - changeMark);
                if (index >= 0) _savepoints.RemoveRange(index + 1, _savepoints.Count - index - 1);
                break;
            case SqlSavepointAction.Released:
                if (index >= 0) _savepoints.RemoveRange(index, _savepoints.Count - index);
                break;
        }

        return ValueTask.CompletedTask;
    }

    private void Enlist(ISqlSessionEnlistment enlistment) {
        if (_enlisted) return;

        _enlisted = true;
        // Joined at once, inside the open transaction, which empties the buffers: the job is added after.
        enlistment.Enlist(this);
    }

    private void Discard() {
        _orderMissed = false;
        _buffer.Clear();
        _changes.Clear();
        _savepoints.Clear();
    }
}
