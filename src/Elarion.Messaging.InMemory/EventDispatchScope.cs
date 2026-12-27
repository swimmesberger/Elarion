using System.Data.Common;
using Elarion.Sql;
using Microsoft.Extensions.Logging;

namespace Elarion.Messaging.InMemory;

/// <summary>
/// Scoped buffer that holds integration events while the transaction they were published in is open, then hands them
/// to the <see cref="EventDispatchPump"/> once it commits. An event published outside any transaction is handed over at
/// once: the writes before it have committed, as the durable bus writes its entry at once.
/// </summary>
/// <remarks>
/// <para>
/// Two kinds of transaction hold the buffer. The scope's SQL session's, on every host with a database (ADR-0142): the
/// buffer takes part in it as an <see cref="ISqlSessionParticipant"/>, enlisted on the first publish, so a commit flushes,
/// a rollback drops what was published inside the transaction, and a rollback to a savepoint drops what was published
/// after the savepoint. And a transaction an EF Core context runs itself, not on the session (a context registered with
/// <c>AddDbContext</c>, or <c>Database.BeginTransaction</c> outside a unit of work): the transaction interceptor reports
/// its start, its end and its savepoints. A context enlisted in the session replays the session's transaction through
/// its interceptors; the replay never reports a start, so the interceptor's calls for it are ignored and the session's
/// own report is the only one.
/// </para>
/// <para>
/// Savepoints of the session are tracked by name, as <c>SettingsChangeDispatch</c> tracks them; a savepoint the buffer
/// never saw was created before it enlisted, so everything it holds from the transaction was published after it. The
/// EF Core interceptor callbacks carry no savepoint name, so a context's own savepoints form a LIFO stack.
/// </para>
/// <para>It is an internal implementation detail of the in-memory integration tier, not a public seam.</para>
/// </remarks>
internal sealed class EventDispatchScope(
    EventDispatchPump pump,
    ILogger<EventDispatchScope> logger,
    ISqlSessionEnlistment? session = null) : ISqlSessionParticipant, IDisposable {
    private readonly List<EventEnvelope> _buffer = [];

    // The session's savepoints the buffer saw created, with its size at the time, oldest first.
    private readonly List<(string Name, int Mark)> _sessionSavepoints = [];

    // The buffer's size at each savepoint of a context's own transaction, in creation (stack) order.
    private readonly Stack<int> _contextSavepoints = new();

    private bool _enlisted;
    private bool _inSessionTransaction;
    private int _sessionTransactionStart;

    // Transactions EF Core contexts began themselves and have not yet ended.
    private int _contextTransactions;

    private bool InTransaction => _inSessionTransaction || _contextTransactions > 0;

    /// <summary>
    /// Holds <paramref name="envelope"/> until the open transaction ends, or hands it to the pump at once when none is
    /// open.
    /// </summary>
    public ValueTask PublishAsync(EventEnvelope envelope, CancellationToken ct) {
        // Enlisting joins an open session transaction at once, so the check below sees it.
        if (!_enlisted && session is not null) {
            _enlisted = true;
            session.Enlist(this);
        }

        if (!InTransaction) return pump.EnqueueAsync(envelope, ct);

        _buffer.Add(envelope);
        return ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    public void Join(DbTransaction transaction) {
        _inSessionTransaction = true;
        _sessionTransactionStart = _buffer.Count;
        _sessionSavepoints.Clear();
    }

    /// <inheritdoc />
    /// <remarks>The buffer holds nothing to write: it flushes after the commit, in <see cref="LeaveAsync"/>.</remarks>
    ValueTask ISqlSessionParticipant.FlushAsync(CancellationToken cancellationToken) {
        return ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    public async ValueTask LeaveAsync(bool committed, CancellationToken cancellationToken) {
        _inSessionTransaction = false;
        _sessionSavepoints.Clear();
        if (!committed) {
            Truncate(_sessionTransactionStart);
            return;
        }

        // The caller's token stays out: the transaction has committed (see EventDispatchPump.EnqueueCommittedAsync).
        if (_contextTransactions == 0) await HandOverAsync().ConfigureAwait(false);
    }

    /// <inheritdoc />
    public ValueTask SavepointAsync(SqlSavepointAction action, string name, CancellationToken cancellationToken) {
        var index = _sessionSavepoints.FindLastIndex(savepoint => string.Equals(savepoint.Name, name, StringComparison.Ordinal));
        switch (action) {
            case SqlSavepointAction.Created:
                _sessionSavepoints.Add((name, _buffer.Count));
                break;
            case SqlSavepointAction.RolledBackTo:
                // The savepoint stays (ROLLBACK TO keeps it); the ones created after it are gone.
                Truncate(index < 0 ? _sessionTransactionStart : _sessionSavepoints[index].Mark);
                if (index >= 0) _sessionSavepoints.RemoveRange(index + 1, _sessionSavepoints.Count - index - 1);
                break;
            case SqlSavepointAction.Released:
                // The savepoint's events stay part of the transaction; it and every later savepoint are gone.
                if (index >= 0) _sessionSavepoints.RemoveRange(index, _sessionSavepoints.Count - index);
                break;
        }

        return ValueTask.CompletedTask;
    }

    /// <summary>An EF Core context began a transaction of its own (not the session's, which a context only uses).</summary>
    public void ContextTransactionStarted() {
        _contextTransactions++;
    }

    /// <summary>
    /// A context's own transaction committed: hands the held events over once no transaction holds them any more. Takes
    /// no token: a caller cancelling after the commit must not lose them.
    /// </summary>
    public ValueTask ContextTransactionCommittedAsync() {
        if (!EndContextTransaction()) return ValueTask.CompletedTask;

        return InTransaction ? ValueTask.CompletedTask : HandOverAsync();
    }

    /// <summary>The synchronous <see cref="ContextTransactionCommittedAsync"/>; see <see cref="FlushSynchronously"/>.</summary>
    public void ContextTransactionCommitted() {
        if (EndContextTransaction() && !InTransaction) FlushSynchronously();
    }

    /// <summary>A context's own transaction rolled back, or its commit failed: drops what it held.</summary>
    public void ContextTransactionRolledBack() {
        if (!EndContextTransaction() || _inSessionTransaction) return;

        _buffer.Clear();
    }

    /// <summary>Records the buffer size for a savepoint created in a context's own transaction.</summary>
    public void PushSavepoint() {
        if (OwnsContextSavepoints) _contextSavepoints.Push(_buffer.Count);
    }

    /// <summary>
    /// Truncates the buffer back to the most recent savepoint of a context's own transaction, dropping every event
    /// published after it. The mark is kept: SQL <c>ROLLBACK TO SAVEPOINT</c> leaves the savepoint intact.
    /// </summary>
    public void RollbackToSavepoint() {
        if (OwnsContextSavepoints && _contextSavepoints.Count > 0) Truncate(_contextSavepoints.Peek());
    }

    /// <summary>Pops the most recent savepoint mark without touching the buffer (SQL <c>RELEASE SAVEPOINT</c>).</summary>
    public void ReleaseSavepoint() {
        if (OwnsContextSavepoints && _contextSavepoints.Count > 0) _contextSavepoints.Pop();
    }

    /// <summary>
    /// Hands every held event of a committed transaction to the pump, applying the channel's back-pressure while the
    /// pump runs. It cannot be cancelled and does not throw for a full channel: an event the pump cannot take is
    /// dropped with an Error log naming it (<see cref="EventDispatchPump.EnqueueCommittedAsync"/>).
    /// </summary>
    private async ValueTask HandOverAsync() {
        if (_buffer.Count == 0) return;

        // Copied first: the buffer must be empty before the next publish, which a wait for room may let in.
        var committed = _buffer.ToArray();
        _buffer.Clear();
        foreach (var envelope in committed) await pump.EnqueueCommittedAsync(envelope).ConfigureAwait(false);
    }

    /// <summary>
    /// Flushes the buffer from a <b>synchronous</b> commit interceptor path via the pump's non-blocking enqueue, so the
    /// commit thread is never blocked on a full delivery channel. See <see cref="EventDispatchPump.EnqueueSynchronously"/>
    /// for the drop-with-Error-log policy.
    /// </summary>
    public void FlushSynchronously() {
        if (_buffer.Count == 0) return;

        foreach (var envelope in _buffer) pump.EnqueueSynchronously(envelope);
        _buffer.Clear();
    }

    /// <summary>
    /// Warns if the scope ends with events still held: they were published inside a transaction that never ended
    /// before the scope did (a unit of work disposed without a commit, which rolls back), so they are dropped. Every
    /// commit and rollback empties what it held, so a non-empty buffer here always names dropped events.
    /// </summary>
    public void Dispose() {
        if (_buffer.Count == 0) return;

        var eventTypes = string.Join(", ", _buffer.Select(e => e.EventType.Name).Distinct(StringComparer.Ordinal));
        logger.LogWarning(
            "{Count} integration event(s) ({EventTypes}) were published inside a transaction that had not committed " +
            "when the scope ended, and were dropped without delivery. The in-memory integration tier delivers an " +
            "event published in a transaction only after that transaction commits.",
            _buffer.Count,
            eventTypes);
    }

    // A context's savepoints count only inside its own transaction: inside the session's, the session reports them.
    private bool OwnsContextSavepoints => _contextTransactions > 0 && !_inSessionTransaction;

    // Whether a context's own transaction was open; a replay of the session's transaction never reported a start.
    private bool EndContextTransaction() {
        if (_contextTransactions == 0) return false;

        _contextTransactions--;
        if (_contextTransactions == 0) _contextSavepoints.Clear();
        return true;
    }

    private void Truncate(int mark) {
        if (mark < _buffer.Count) _buffer.RemoveRange(mark, _buffer.Count - mark);
    }
}
