using System.Data.Common;
using Elarion.Sql;
using Microsoft.Extensions.Logging;

namespace Elarion.Settings.Sql;

/// <summary>
/// The per-scope buffer of settings changes written inside the unit of work, and the session participant that
/// announces them once the session's transaction commits (ADR-0142). A rollback drops the buffer; a rollback to a
/// savepoint drops what was buffered after that savepoint, so a partial rollback (the idempotency decorator undoing a
/// failed command's writes while still committing the failure record) never announces a change that did not persist.
/// </summary>
/// <remarks>
/// The dispatch enlists in the session on the first deferred change, so a scope that writes no setting inside a
/// transaction never takes part in one. Savepoints it learns of after it enlisted are tracked by name; a savepoint
/// it never saw was created before it enlisted, so everything it holds was buffered after that savepoint.
/// </remarks>
internal sealed class SettingsChangeDispatch(
    ISettingsChangePublisher publisher,
    ILogger<SettingsChangeDispatch> logger) : ISqlSessionParticipant {
    private readonly List<(SettingsScope Scope, string Key)> _buffer = [];

    // The buffer's high-water mark when each known savepoint was created, oldest first.
    private readonly List<(string Name, int Mark)> _savepoints = [];
    private bool _enlisted;

    /// <summary>Enlists the dispatch in the session's transaction, once per scope.</summary>
    public void EnlistIn(ISqlSessionEnlistment enlistment) {
        if (_enlisted) return;

        _enlisted = true;
        enlistment.Enlist(this);
    }

    /// <summary>Announces a change now: the write it reports is already durable.</summary>
    public void PublishNow(SettingsScope scope, string key) {
        Announce(scope, key);
    }

    /// <summary>Buffers a change until the session's transaction ends.</summary>
    public void Defer(SettingsScope scope, string key) {
        _buffer.Add((scope, key));
    }

    /// <inheritdoc />
    public void Join(DbTransaction transaction) {
        // Nothing buffered belongs to a transaction that ended; a new one starts empty.
        Discard();
    }

    /// <inheritdoc />
    public ValueTask FlushAsync(CancellationToken cancellationToken) {
        return ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    public ValueTask LeaveAsync(bool committed, CancellationToken cancellationToken) {
        if (committed) {
            // Copied first: a watcher that writes a setting outside a transaction must not change the list mid-loop.
            var announced = _buffer.ToArray();
            Discard();
            foreach (var (scope, key) in announced) Announce(scope, key);
        }
        else {
            Discard();
        }

        return ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    public ValueTask SavepointAsync(SqlSavepointAction action, string name, CancellationToken cancellationToken) {
        var index = _savepoints.FindLastIndex(savepoint => string.Equals(savepoint.Name, name, StringComparison.Ordinal));
        switch (action) {
            case SqlSavepointAction.Created:
                _savepoints.Add((name, _buffer.Count));
                break;
            case SqlSavepointAction.RolledBackTo:
                // An unknown savepoint was created before the dispatch enlisted: everything buffered is after it.
                var mark = index < 0 ? 0 : _savepoints[index].Mark;
                if (mark < _buffer.Count) _buffer.RemoveRange(mark, _buffer.Count - mark);
                if (index >= 0) _savepoints.RemoveRange(index + 1, _savepoints.Count - index - 1);
                break;
            case SqlSavepointAction.Released:
                // The savepoint's work stays part of the transaction; it and every later savepoint are gone.
                if (index >= 0) _savepoints.RemoveRange(index, _savepoints.Count - index);
                break;
        }

        return ValueTask.CompletedTask;
    }

    private void Discard() {
        _buffer.Clear();
        _savepoints.Clear();
    }

    private void Announce(SettingsScope scope, string key) {
        try {
            publisher.Publish(scope, key);
        }
        catch (Exception ex) {
            // Publishing fires in-process watch-token callbacks synchronously; a throwing watcher must not
            // propagate out of the store write or the committing transaction.
            logger.LogDebug(
                ex, "A settings change watcher threw while being notified of '{Key}' in scope '{Scope}'.", key,
                scope.Kind);
        }
    }
}
