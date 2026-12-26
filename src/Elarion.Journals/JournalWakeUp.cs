using System.Data.Common;
using Elarion.Sql;
using Elarion.WorkerStores;
using Microsoft.Extensions.Options;

namespace Elarion.Journals;

/// <summary>Wakes this node's worker.</summary>
internal sealed class JournalWakeUp : StoreSignal {
    private volatile JournalWorker? _worker;

    /// <summary>The worker whose loop runs on this node, or <see langword="null"/>.</summary>
    public JournalWorker? Worker {
        get => _worker;
        set => _worker = value;
    }
}

/// <summary>Tells this node's worker, and those of the others, that something was appended or that the workers changed.</summary>
internal sealed class JournalHints(JournalWakeUp wakeUp, IOptionsMonitor<JournalsOptions> options, ISqlHints? hints = null) {
    public const string Channel = "elarion_journals";

    // After the store's name: the workers of the store changed, or what an operator said of a consumer.
    private const string Changed = "!";
    private const string Appended = "+";

    private bool ReachesOthers => hints is not null && options.CurrentValue.WakeOtherNodes;

    /// <summary>Entries were appended. The other nodes do not hear of it when they have no consumer.</summary>
    public void Committed(string store) {
        var worker = wakeUp.Worker;
        if (worker is not null) wakeUp.Signal(store);
        if (ReachesOthers && worker?.IsAlone(store) != true) hints!.Send(Channel, store + Appended);
    }

    /// <summary>A worker came, went or let go of a slice, or an operator changed a consumer.</summary>
    public void WorkersChanged(string store) {
        wakeUp.Worker?.Reassign(store);
        wakeUp.Signal(store);
        TellOthers(store);
    }

    /// <summary>As <see cref="WorkersChanged"/>, from this node's worker, which knows it.</summary>
    public void TellOthers(string store) {
        if (ReachesOthers) hints!.Send(Channel, store + Changed);
    }

    public void WakeOwn(string store) {
        wakeUp.Signal(store);
    }

    public IAsyncDisposable? Listen(JournalWorker worker) {
        return ReachesOthers ? hints!.Listen(Channel, new Listener(worker, wakeUp)) : null;
    }

    private sealed class Listener(JournalWorker worker, JournalWakeUp wakeUp) : ISqlHintListener {
        public void Received(string name) {
            if (name.Length == 0) return;

            var store = name[..^1];
            if (name.EndsWith(Changed, StringComparison.Ordinal)) worker.Reassign(store);
            wakeUp.Signal(store);
        }

        // Also after a broken connection: the hints sent meanwhile are gone.
        public void Listening() {
            wakeUp.SignalAll();
        }
    }
}

/// <summary>What a scope's transaction did to a journal, told to <see cref="JournalHints"/> once it committed.</summary>
internal sealed class JournalCommitted(JournalHints hints, ISqlSession session, ISqlSessionEnlistment enlistment) : ISqlSessionParticipant {
    private string? _appended;
    private string? _changed;
    private bool _enlisted;

    /// <summary>Whether the open transaction wrote the rows of a consumer, which are not there until it commits.</summary>
    public bool Prepared { get; private set; }

    public void Appended(string store) {
        if (session.CurrentTransaction is null) hints.Committed(store);
        else {
            Enlist();
            _appended = store;
        }
    }

    public void Changed(string store) {
        if (session.CurrentTransaction is null) hints.WorkersChanged(store);
        else {
            Enlist();
            _changed = store;
        }
    }

    public void PreparedHere() {
        Enlist();
        Prepared = true;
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
            if (_changed is not null) hints.WorkersChanged(_changed);
            if (_appended is not null) hints.Committed(_appended);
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
        _appended = null;
        _changed = null;
        Prepared = false;
    }
}
