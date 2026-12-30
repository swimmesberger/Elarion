using System.Data.Common;
using Elarion.Abstractions.Coordination;
using Elarion.Coordination;
using Elarion.Sql;
using Elarion.WorkerStores;
using Microsoft.Extensions.Options;

namespace Elarion.Queues;

/// <summary>Wakes this node's worker, for one store or for every one.</summary>
internal sealed class QueueWakeUp : StoreSignal {
    private volatile QueueWorker? _worker;

    /// <summary>The worker whose loop runs on this node, or <see langword="null"/>.</summary>
    public QueueWorker? Worker {
        get => _worker;
        set => _worker = value;
    }
}

/// <summary>
/// What the commit of a due message does (FR-021): it wakes this node's worker, and the other nodes' when this one cannot
/// start the message, so ten nodes do not all wake for each one. A lost hint costs a poll.
/// </summary>
internal sealed class QueueHints(QueueWakeUp wakeUp, IOptionsMonitor<QueuesOptions> options, QueueCatalog catalog, INodeHints hints) {
    public const string Channel = "elarion_queues";

    /// <summary>Names a running message that was asked to stop.</summary>
    public const string CancelChannel = "elarion_queues_cancel";

    /// <summary>Whether the host is set up for several nodes, whatever this node tells them.</summary>
    public bool HasSeveralNodes => hints.ReachesOtherNodes;

    /// <summary>Whether a message of this node may wake another one.</summary>
    public bool ReachesOthers => HasSeveralNodes && options.CurrentValue.WakeOtherNodes;

    public void Committed(string store, string queue, string? role) {
        // No worker claims it: its layer or the application rings the consumer.
        if (catalog.IsOutside(queue)) return;

        var worker = wakeUp.Worker;
        if (worker is not null) wakeUp.Signal(store);
        if (ReachesOthers && worker?.CanStart(queue, role) != true) hints.Send(Channel, store + "/" + queue);
    }

    /// <summary>A queue goes on: it may have gathered more than one node has room for.</summary>
    public void Resumed(string store, string queue) {
        wakeUp.Signal(store);
        if (ReachesOthers) hints.Send(Channel, store + "/" + queue);
    }

    /// <summary>A running message was asked to stop; the lease's renewal tells the node that missed it.</summary>
    public void CancelRequested(string store, Guid message) {
        if (wakeUp.Worker?.Cancel(store, message) != true && ReachesOthers) hints.Send(CancelChannel, store + "/" + message.ToString("N"));
    }

    public void WakeOwn(string store) {
        wakeUp.Signal(store);
    }

    /// <summary>A due message may have been written, but nobody knows whether it was: only this node looks.</summary>
    public void MayBeCommitted(string store, string queue) {
        if (!catalog.IsOutside(queue)) wakeUp.Signal(store);
    }

    /// <summary>
    /// A message will be due at <paramref name="due"/>, or over at <paramref name="over"/>. No node is woken for it: this one looks
    /// then, and the others find it as they poll.
    /// </summary>
    public void Coming(string store, DateTimeOffset? due, DateTimeOffset? over) {
        wakeUp.Worker?.Coming(store, due, over);
    }

    public void OrderMissed(string store) {
        wakeUp.Worker?.OrderMissed(store);
        wakeUp.Signal(store);
    }

    public IReadOnlyList<IAsyncDisposable> Listen(QueueWorker worker) {
        if (ReachesOthers)
            return [hints.Listen(Channel, new Listener(worker, wakeUp)), hints.Listen(CancelChannel, new CancelListener(worker))];

        // The only node hears here that another one was at work without its knowing (ADR-0300, point 12).
        return HasSeveralNodes ? [] : [hints.Listen(Channel, new Listener(worker, wakeUp))];
    }

    private sealed class CancelListener(QueueWorker worker) : INodeHintListener {
        public void Received(string name) {
            var slash = name.IndexOf('/', StringComparison.Ordinal);
            if (slash >= 0 && Guid.TryParseExact(name[(slash + 1)..], "N", out var message)) worker.Cancel(name[..slash], message);
        }

        public void Listening() {
        }
    }

    private sealed class Listener(QueueWorker worker, QueueWakeUp wakeUp) : INodeHintListener {
        public void Received(string name) {
            // The key of a store has no slash, and a queue's name may have one.
            var slash = name.IndexOf('/', StringComparison.Ordinal);
            if (slash >= 0 && worker.CanStart(name[(slash + 1)..], null)) wakeUp.Signal(name[..slash]);
        }

        // Also after a broken connection: the hints sent meanwhile are gone.
        public void Listening() {
            wakeUp.SignalAll();
        }
    }
}

/// <summary>
/// What a scope's transaction sent, told to <see cref="QueueHints"/> once it committed. A commit that failed may have reached the
/// database all the same, and a <see cref="System.Transactions.TransactionScope"/> commits after the session let go of it. This
/// node then looks, which costs a statement at most, because a worker that rests would find the message late (ADR-0322).
/// </summary>
internal sealed class QueueCommitted(QueueHints hints, ISqlSession session, ISqlSessionEnlistment enlistment) : ISqlSessionParticipant {
    // A rollback to a savepoint leaves what came after it: a wake-up too many costs one look.
    private readonly HashSet<(string Store, string Queue, string? Role)> _sent = [];
    private readonly HashSet<string> _resumed = [];
    private readonly HashSet<(string Store, Guid Message)> _cancelRequested = [];
    private readonly List<Action> _measures = [];
    private string? _store;
    private DateTimeOffset? _due;
    private DateTimeOffset? _over;
    private bool _orderMissed;
    private bool _isCommitting;
    private bool _enlisted;

    /// <summary>A due message was written in the session's transaction, or alone when there is none.</summary>
    public void Sent(string store, string queue, string? role) {
        if (session.CurrentTransaction is null) {
            hints.Committed(store, queue, role);
            AmbientCommit.Afterwards((hints, store, queue), static sent => sent.hints.MayBeCommitted(sent.store, sent.queue));
        }
        else {
            Enlist();
            _sent.Add((store, queue, role));
        }
    }

    /// <summary>
    /// A message was written that is due later, at <paramref name="due"/>, or that is over at <paramref name="over"/> when nothing
    /// happens before; null for what does not apply.
    /// </summary>
    public void Coming(string store, DateTimeOffset? due, DateTimeOffset? over) {
        if (due is null && over is null) return;

        if (session.CurrentTransaction is null) {
            hints.Coming(store, due, over);
            AmbientCommit.Afterwards((hints, store, due, over), static told => told.hints.Coming(told.store, told.due, told.over));
        }
        else {
            Enlist();
            _store = store;
            _due = Earlier(_due, due);
            _over = Earlier(_over, over);
        }
    }

    public void Resumed(string store, string queue) {
        if (session.CurrentTransaction is null) {
            hints.Resumed(store, queue);
            AmbientCommit.Afterwards((hints, store), static told => told.hints.WakeOwn(told.store));
        }
        else {
            Enlist();
            _store = store;
            _resumed.Add(queue);
        }
    }

    public void CancelRequested(string store, Guid message) {
        if (session.CurrentTransaction is null) hints.CancelRequested(store, message);
        else {
            Enlist();
            _cancelRequested.Add((store, message));
        }
    }

    public void OrderMissed(string store) {
        Enlist();
        _store = store;
        _orderMissed = true;
    }

    /// <summary>Records metrics once the session's transaction committed, or now when there is none.</summary>
    public void Measured(Action record) {
        if (session.CurrentTransaction is null) record();
        else {
            Enlist();
            _measures.Add(record);
        }
    }

    /// <inheritdoc />
    public void Join(DbTransaction transaction) {
        Forget();
    }

    /// <inheritdoc />
    public ValueTask FlushAsync(CancellationToken cancellationToken) {
        _isCommitting = true;
        return ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    public ValueTask LeaveAsync(bool committed, CancellationToken cancellationToken) {
        if (committed || _isCommitting) hints.Coming(_store ?? "", _due, _over);
        if (!committed && _isCommitting) {
            if (_orderMissed) hints.OrderMissed(_store!);
            if (_resumed.Count > 0) hints.WakeOwn(_store!);
            foreach (var (store, queue, _) in _sent) hints.MayBeCommitted(store, queue);
        }

        if (committed) {
            if (_orderMissed) hints.OrderMissed(_store!);
            foreach (var queue in _resumed) hints.Resumed(_store!, queue);
            foreach (var (store, message) in _cancelRequested) hints.CancelRequested(store, message);
            foreach (var (store, queue, role) in _sent) hints.Committed(store, queue, role);
            foreach (var record in _measures) record();
        }

        Forget();
        return ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    public ValueTask SavepointAsync(SqlSavepointAction action, string name, CancellationToken cancellationToken) {
        return ValueTask.CompletedTask;
    }

    private void Enlist() {
        if (_enlisted) return;

        _enlisted = true;
        enlistment.Enlist(this);
    }

    private void Forget() {
        _sent.Clear();
        _resumed.Clear();
        _cancelRequested.Clear();
        _measures.Clear();
        _due = _over = null;
        _orderMissed = false;
        _isCommitting = false;
    }

    private static DateTimeOffset? Earlier(DateTimeOffset? known, DateTimeOffset? at) {
        return known is null || at < known ? at ?? known : known;
    }
}
