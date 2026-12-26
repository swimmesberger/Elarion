using System.Data.Common;
using Elarion.Sql;

namespace Elarion.Jobs;

/// <summary>
/// What a transaction did with jobs, told once it committed: the client events (spec 0082, FR-028) and the counts
/// (spec 0068, FR-048). Of a job that changed twice, as one that ended and was given another end, the last counts.
/// </summary>
internal sealed class JobsCommitted(JobChangeFeed changes) : ISqlSessionParticipant {
    private readonly List<JobChange> _changes = [];
    private readonly List<JobMeasure> _measures = [];

    // The lengths of both lists when each known savepoint was created, oldest first.
    private readonly List<(string Name, int Changes, int Measures)> _savepoints = [];
    private bool _enlisted;

    /// <summary>Tells a change of the scope's transaction after its commit, or at once outside one.</summary>
    public static void Changed(ISqlSession session, IServiceProvider services, JobChange change) {
        if (services.GetService(typeof(JobChangeFeed)) is not JobChangeFeed { IsActive: true } feed) return;

        if (session.CurrentTransaction is null) feed.Changed(change);
        else if (Of(services) is { } committed) committed._changes.Add(change);
    }

    /// <summary>Counts what the scope's transaction did after its commit, or at once outside one.</summary>
    public static void Measured(ISqlSession session, IServiceProvider services, JobMeasure measure) {
        if (session.CurrentTransaction is null) JobTelemetry.Record(measure);
        else if (Of(services) is { } committed) committed._measures.Add(measure);
    }

    // Null in a session whose commit nobody can follow, such as a test's that wraps the caller's transaction.
    private static JobsCommitted? Of(IServiceProvider services) {
        if (services.GetService(typeof(ISqlSessionEnlistment)) is not ISqlSessionEnlistment enlistment
            || services.GetService(typeof(JobsCommitted)) is not JobsCommitted committed)
            return null;

        if (!committed._enlisted) {
            committed._enlisted = true;
            // Joined at once, inside the open transaction, which empties the lists: what is told is added after.
            enlistment.Enlist(committed);
        }

        return committed;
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
        var changed = committed ? _changes.ToArray() : [];
        var measured = committed ? _measures.ToArray() : [];
        Discard();
        foreach (var change in changed) changes.Changed(change);
        for (var index = 0; index < measured.Length; index++) {
            var later = false;
            for (var next = index + 1; next < measured.Length && !later; next++) later = measured[next].Id == measured[index].Id;
            if (!later) JobTelemetry.Record(measured[index]);
        }

        return ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    public ValueTask SavepointAsync(SqlSavepointAction action, string name, CancellationToken cancellationToken) {
        var index = _savepoints.FindLastIndex(savepoint => string.Equals(savepoint.Name, name, StringComparison.Ordinal));
        switch (action) {
            case SqlSavepointAction.Created:
                _savepoints.Add((name, _changes.Count, _measures.Count));
                break;
            case SqlSavepointAction.RolledBackTo:
                // A savepoint created before this enlisted: everything held is after it.
                var (_, changed, measured) = index < 0 ? (name, 0, 0) : _savepoints[index];
                if (changed < _changes.Count) _changes.RemoveRange(changed, _changes.Count - changed);
                if (measured < _measures.Count) _measures.RemoveRange(measured, _measures.Count - measured);
                if (index >= 0) _savepoints.RemoveRange(index + 1, _savepoints.Count - index - 1);
                break;
            case SqlSavepointAction.Released:
                if (index >= 0) _savepoints.RemoveRange(index, _savepoints.Count - index);
                break;
        }

        return ValueTask.CompletedTask;
    }

    private void Discard() {
        _changes.Clear();
        _measures.Clear();
        _savepoints.Clear();
    }
}
