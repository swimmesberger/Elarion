using System.Data.Common;
using Elarion.Sql;

namespace Elarion.CommitNotices;

/// <summary>
/// Runs what a change of a store is told by once its transaction committed, and drops what was rolled back: a metric of something that did
/// not happen is wrong. Registered per scope, by each package that has it compiled in.
/// </summary>
internal sealed class CommitNotice : ISqlSessionParticipant {
    private readonly List<Action> _committed = [];

    // How many there were when each savepoint was created, the oldest first.
    private readonly List<(string Name, int Mark)> _savepoints = [];
    private bool _enlisted;

    public void AfterCommit(ISqlSession session, Action action) {
        if (session.CurrentTransaction is null || session is not ISqlSessionEnlistment enlistment) {
            action();
            return;
        }

        if (!_enlisted) {
            _enlisted = true;
            // It joins the open transaction at once, which empties what it holds: the action is added after.
            enlistment.Enlist(this);
        }

        _committed.Add(action);
    }

    /// <inheritdoc />
    public void Join(DbTransaction transaction) {
        Clear();
    }

    /// <inheritdoc />
    public ValueTask FlushAsync(CancellationToken cancellationToken) {
        return ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    public ValueTask LeaveAsync(bool committed, CancellationToken cancellationToken) {
        if (committed)
            foreach (var action in _committed)
                action();
        Clear();
        return ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    public ValueTask SavepointAsync(SqlSavepointAction action, string name, CancellationToken cancellationToken) {
        var index = _savepoints.FindLastIndex(savepoint => savepoint.Name == name);
        switch (action) {
            case SqlSavepointAction.Created:
                _savepoints.Add((name, _committed.Count));
                break;
            case SqlSavepointAction.RolledBackTo:
                // One created before this joined: everything is after it.
                var mark = index < 0 ? 0 : _savepoints[index].Mark;
                _committed.RemoveRange(mark, _committed.Count - mark);
                _savepoints.RemoveRange(index + 1, _savepoints.Count - index - 1);
                break;
            case SqlSavepointAction.Released:
                if (index >= 0) _savepoints.RemoveRange(index, _savepoints.Count - index);
                break;
        }

        return ValueTask.CompletedTask;
    }

    private void Clear() {
        _committed.Clear();
        _savepoints.Clear();
    }
}
