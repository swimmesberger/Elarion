using System.Data.Common;
using Elarion.Abstractions.Coordination;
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

    /// <summary>Whether a message of this node may wake another one.</summary>
    public bool ReachesOthers => hints.ReachesOtherNodes && options.CurrentValue.WakeOtherNodes;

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

    public void OrderMissed(string store) {
        wakeUp.Worker?.OrderMissed(store);
        wakeUp.Signal(store);
    }

    public IReadOnlyList<IAsyncDisposable> Listen(QueueWorker worker) {
        return ReachesOthers
            ? [hints.Listen(Channel, new Listener(worker, wakeUp)), hints.Listen(CancelChannel, new CancelListener(worker))]
            : [];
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
            // A tenant's id has no slash, and a queue's name may have one.
            var slash = name.IndexOf('/', StringComparison.Ordinal);
            if (slash >= 0 && worker.CanStart(name[(slash + 1)..], null)) wakeUp.Signal(name[..slash]);
        }

        // Also after a broken connection: the hints sent meanwhile are gone.
        public void Listening() {
            wakeUp.SignalAll();
        }
    }
}

/// <summary>What a scope's transaction sent, told to <see cref="QueueHints"/> once it committed.</summary>
internal sealed class QueueCommitted(QueueHints hints, ISqlSession session, ISqlSessionEnlistment enlistment) : ISqlSessionParticipant {
    // A rollback to a savepoint leaves what came after it: a wake-up too many costs one look.
    private readonly HashSet<(string Store, string Queue, string? Role)> _sent = [];
    private readonly HashSet<string> _resumed = [];
    private readonly HashSet<(string Store, Guid Message)> _cancelRequested = [];
    private readonly List<Action> _measures = [];
    private string? _store;
    private bool _orderMissed;
    private bool _enlisted;

    /// <summary>A due message was written in the session's transaction, or alone when there is none.</summary>
    public void Sent(string store, string queue, string? role) {
        if (session.CurrentTransaction is null) hints.Committed(store, queue, role);
        else {
            Enlist();
            _sent.Add((store, queue, role));
        }
    }

    public void Resumed(string store, string queue) {
        if (session.CurrentTransaction is null) hints.Resumed(store, queue);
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
        return ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    public ValueTask LeaveAsync(bool committed, CancellationToken cancellationToken) {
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
        _orderMissed = false;
    }
}
