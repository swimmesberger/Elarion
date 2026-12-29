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
/// The transaction is the scope's SQL session's (ADR-0142): the buffer takes part in it as an
/// <see cref="ISqlSessionParticipant"/>, enlisted on the first publish, so a commit flushes, a rollback drops what was
/// published inside the transaction, and a rollback to a savepoint drops what was published after the savepoint. A
/// transaction begun on a connection that is not the session's is not seen, and an event published in it is delivered at
/// once.
/// </para>
/// <para>
/// Savepoints are tracked by name, as <c>SettingsChangeDispatch</c> tracks them; a savepoint the buffer never saw was
/// created before it enlisted, so everything it holds from the transaction was published after it.
/// </para>
/// <para>It is an internal implementation detail of the in-memory integration tier, not a public seam.</para>
/// </remarks>
internal sealed class EventDispatchScope(
    EventDispatchPump pump,
    ILogger<EventDispatchScope> logger,
    ISqlSessionEnlistment? session = null) : ISqlSessionParticipant, IDisposable {
    private readonly List<EventEnvelope> _buffer = [];

    // The savepoints the buffer saw created, with its size at the time, oldest first.
    private readonly List<(string Name, int Mark)> _savepoints = [];

    private bool _enlisted;
    private bool _inTransaction;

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

        if (!_inTransaction) return pump.EnqueueAsync(envelope, ct);

        _buffer.Add(envelope);
        return ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    public void Join(DbTransaction transaction) {
        _inTransaction = true;
        _savepoints.Clear();
    }

    /// <inheritdoc />
    /// <remarks>The buffer holds nothing to write: it flushes after the commit, in <see cref="LeaveAsync"/>.</remarks>
    ValueTask ISqlSessionParticipant.FlushAsync(CancellationToken cancellationToken) {
        return ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    public async ValueTask LeaveAsync(bool committed, CancellationToken cancellationToken) {
        _inTransaction = false;
        _savepoints.Clear();
        if (!committed) {
            _buffer.Clear();
            return;
        }

        // The caller's token stays out: the transaction has committed (see EventDispatchPump.EnqueueCommittedAsync).
        await HandOverAsync().ConfigureAwait(false);
    }

    /// <inheritdoc />
    public ValueTask SavepointAsync(SqlSavepointAction action, string name, CancellationToken cancellationToken) {
        var index = _savepoints.FindLastIndex(savepoint => string.Equals(savepoint.Name, name, StringComparison.Ordinal));
        switch (action) {
            case SqlSavepointAction.Created:
                _savepoints.Add((name, _buffer.Count));
                break;
            case SqlSavepointAction.RolledBackTo:
                // The savepoint stays (ROLLBACK TO keeps it); the ones created after it are gone.
                Truncate(index < 0 ? 0 : _savepoints[index].Mark);
                if (index >= 0) _savepoints.RemoveRange(index + 1, _savepoints.Count - index - 1);
                break;
            case SqlSavepointAction.Released:
                // The savepoint's events stay part of the transaction; it and every later savepoint are gone.
                if (index >= 0) _savepoints.RemoveRange(index, _savepoints.Count - index);
                break;
        }

        return ValueTask.CompletedTask;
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

    private void Truncate(int mark) {
        if (mark < _buffer.Count) _buffer.RemoveRange(mark, _buffer.Count - mark);
    }
}
