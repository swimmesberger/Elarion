using System.Data.Common;
using Elarion.Coordination;
using Elarion.Sql;

namespace Elarion.ClientCommands;

/// <summary>
/// Once the transaction that changed commands is committed, wakes who watches for them and measures those that ended.
/// </summary>
/// <remarks>
/// A wake too many costs one look, so a rollback to a savepoint drops none, and a commit that failed wakes as well: it may have
/// reached the database. What was undone is not measured.
/// </remarks>
internal sealed class ClientCommandNotice(ClientCommandWakes wakes) : ISqlSessionParticipant {
    private readonly HashSet<string> _keys = new(StringComparer.Ordinal);
    private readonly List<LedgerCommand> _ended = [];

    // How many had ended when each savepoint was created, the oldest first.
    private readonly List<(string Name, int Mark)> _savepoints = [];
    private bool _enlisted;
    private bool _isCommitting;

    /// <summary>
    /// Wakes somebody now, for a change that was written without a transaction of the session, and once more when a
    /// <see cref="System.Transactions.TransactionScope"/> around it ends.
    /// </summary>
    public static void WakeNow<T>(T state, Action<T> wake) {
        wake(state);
        AmbientCommit.Afterwards(state, wake);
    }

    public void AfterCommit(ISqlSessionEnlistment session, string? key, LedgerCommand? ended) {
        if (!_enlisted) {
            _enlisted = true;
            // It joins the open transaction at once, which empties what it holds: the change is added after.
            session.Enlist(this);
        }

        if (key is not null) _keys.Add(key);
        if (ended is not null) _ended.Add(ended);
    }

    /// <inheritdoc />
    public void Join(DbTransaction transaction) {
        Clear();
    }

    /// <inheritdoc />
    public ValueTask FlushAsync(CancellationToken cancellationToken) {
        _isCommitting = true;
        return ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    public ValueTask LeaveAsync(bool committed, CancellationToken cancellationToken) {
        if (committed)
            foreach (var command in _ended)
                ClientCommandTelemetry.RecordEnded(command);
        if (committed || _isCommitting)
            foreach (var key in _keys)
                wakes.Send(key);

        Clear();
        return ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    public ValueTask SavepointAsync(SqlSavepointAction action, string name, CancellationToken cancellationToken) {
        var index = _savepoints.FindLastIndex(savepoint => savepoint.Name == name);
        switch (action) {
            case SqlSavepointAction.Created:
                _savepoints.Add((name, _ended.Count));
                break;
            case SqlSavepointAction.RolledBackTo:
                // One created before this joined: everything that ended is after it.
                var mark = index < 0 ? 0 : _savepoints[index].Mark;
                _ended.RemoveRange(mark, _ended.Count - mark);
                _savepoints.RemoveRange(index + 1, _savepoints.Count - index - 1);
                break;
            case SqlSavepointAction.Released:
                if (index >= 0) _savepoints.RemoveRange(index, _savepoints.Count - index);
                break;
        }

        return ValueTask.CompletedTask;
    }

    private void Clear() {
        _keys.Clear();
        _ended.Clear();
        _savepoints.Clear();
        _isCommitting = false;
    }
}
