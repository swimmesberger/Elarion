using System.Data.Common;
using Elarion.Abstractions.Workflows;
using Elarion.ClientEventFeeds;
using Elarion.Sql;
using Elarion.Workflows.Operations;
using Microsoft.Extensions.Logging;

namespace Elarion.Workflows;

/// <summary>
/// One change of a run, or of a step of it, as its client event tells it (spec 0083, FR-046): where it stands, and who may
/// be told.
/// </summary>
/// <param name="RunId">The run's id.</param>
/// <param name="Workflow">The workflow's name the run is stored under.</param>
/// <param name="Step">The step's or the record's name; <see langword="null"/> for a change of the run itself.</param>
/// <param name="Position">The step's place in the run, from 1.</param>
/// <param name="State">The record's state; <see langword="null"/> while the step's handler runs.</param>
/// <param name="RunState">The run's state, for a change of the run itself.</param>
/// <param name="Tenant">The tenant it is published for, or <see langword="null"/> for none.</param>
/// <param name="NoTenant">Whether it is published for the subscribers in no tenant as well.</param>
internal sealed record WorkflowChange(
    Guid RunId,
    string Workflow,
    string? Step,
    int? Position,
    WorkflowStepState? State,
    WorkflowRunState? RunState,
    string? Tenant,
    bool NoTenant) {
    /// <summary>The client event of the change: never the key, the input, the request, the answer or the error.</summary>
    public WorkflowChanged ToEvent() {
        return new WorkflowChanged {
            RunId = RunId, Workflow = Workflow, Step = Step, Position = Position, State = State, RunState = RunState
        };
    }
}

/// <summary>
/// Publishes the changes of runs and the starts and ends of their steps as the client event <c>workflows.changed</c> (spec
/// 0083, FR-046), on this node, without ever making an advance wait: the last change of each run and step in a window of a quarter of a second, once per
/// audience, or one event that tells an audience of more than 50 of them to read again, as the job store's
/// <c>jobs.changed</c> (<see cref="ClientEventFeed{TKey, TChange, TEvent}"/> says how). It is off when the host has no
/// client events, or its topics do not include <c>workflows.changed</c> (the host does not have the Workflows module).
/// </summary>
internal sealed class WorkflowChangeFeed(IServiceProvider services, TimeProvider time, ILogger<WorkflowChangeFeed> logger)
    : ClientEventFeed<(Guid RunId, string? Step), WorkflowChange, WorkflowChanged>(services, time, logger) {
    /// <inheritdoc />
    protected override WorkflowChanged ReadAgain { get; } = new() { ReadAgain = true };

    /// <inheritdoc />
    protected override (Guid RunId, string? Step) KeyOf(WorkflowChange change) => (change.RunId, change.Step);

    /// <inheritdoc />
    protected override (string? Tenant, bool NoTenant) AudienceOf(WorkflowChange change) => (change.Tenant, change.NoTenant);

    /// <inheritdoc />
    protected override WorkflowChanged ToEvent(WorkflowChange change) => change.ToEvent();
}

/// <summary>
/// The changes of runs and steps a transaction recorded, held until it ends (spec 0083, FR-046): handed to the
/// <see cref="WorkflowChangeFeed"/> when it commits, dropped when it rolls back, and those after a savepoint dropped when
/// the transaction rolls back to it. One per scope, joined to the scope's session the first time a change is held, as the
/// job store's <c>JobsCommitted</c> holds the changes of jobs.
/// </summary>
internal sealed class WorkflowsCommitted(WorkflowChangeFeed changes) : ISqlSessionParticipant {
    // Changes of runs and steps, and counts of runs (FR-048), in the order the transaction made them.
    private readonly List<object> _held = [];

    // The length of the held changes when each known savepoint was created, oldest first.
    private readonly List<(string Name, int Mark)> _savepoints = [];
    private bool _enlisted;

    /// <summary>
    /// Hands <paramref name="change"/> to the feed once the transaction of <paramref name="session"/> committed, or now
    /// outside one. A transaction the scope cannot follow announces nothing: the change is a hint.
    /// </summary>
    public static void AfterCommit(ISqlSession session, IServiceProvider services, WorkflowChangeFeed feed,
        WorkflowChange change) {
        if (session.CurrentTransaction is null) {
            feed.Changed(change);
            return;
        }

        if (services.GetService(typeof(ISqlSessionEnlistment)) is ISqlSessionEnlistment enlistment
            && services.GetService(typeof(WorkflowsCommitted)) is WorkflowsCommitted committed)
            committed.Add(enlistment, change);
    }

    /// <summary>
    /// Counts <paramref name="count"/> once the transaction of <paramref name="session"/> committed, or now outside one
    /// (FR-048). A transaction the scope cannot follow counts nothing, as the job store counts.
    /// </summary>
    public static void AfterCommit(ISqlSession session, IServiceProvider services, WorkflowCount count) {
        if (session.CurrentTransaction is null) {
            count.Record();
            return;
        }

        if (services.GetService(typeof(ISqlSessionEnlistment)) is ISqlSessionEnlistment enlistment
            && services.GetService(typeof(WorkflowsCommitted)) is WorkflowsCommitted committed)
            committed.Add(enlistment, count);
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
        var told = committed ? _held.ToArray() : [];
        Discard();
        foreach (var item in told)
            switch (item) {
                case WorkflowChange change:
                    changes.Changed(change);
                    break;
                case WorkflowCount count:
                    count.Record();
                    break;
            }

        return ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    public ValueTask SavepointAsync(SqlSavepointAction action, string name, CancellationToken cancellationToken) {
        var index = _savepoints.FindLastIndex(savepoint => string.Equals(savepoint.Name, name, StringComparison.Ordinal));
        switch (action) {
            case SqlSavepointAction.Created:
                _savepoints.Add((name, _held.Count));
                break;
            case SqlSavepointAction.RolledBackTo:
                // A savepoint created before this enlisted: everything held is after it.
                var mark = index < 0 ? 0 : _savepoints[index].Mark;
                if (mark < _held.Count) _held.RemoveRange(mark, _held.Count - mark);
                if (index >= 0) _savepoints.RemoveRange(index + 1, _savepoints.Count - index - 1);
                break;
            case SqlSavepointAction.Released:
                if (index >= 0) _savepoints.RemoveRange(index, _savepoints.Count - index);
                break;
        }

        return ValueTask.CompletedTask;
    }

    private void Add(ISqlSessionEnlistment enlistment, object item) {
        if (!_enlisted) {
            _enlisted = true;
            // Joined at once, inside the open transaction, which empties the held changes: the change is added after.
            enlistment.Enlist(this);
        }

        _held.Add(item);
    }

    private void Discard() {
        _held.Clear();
        _savepoints.Clear();
    }
}

/// <summary>
/// A count of a run that a transaction made (spec 0083, FR-048), held until it commits: a start or an end.
/// </summary>
/// <param name="Workflow">The workflow's current name.</param>
/// <param name="Outcome">The state the run ended in; <see langword="null"/> for a start.</param>
internal sealed record WorkflowCount(string Workflow, string? Outcome) {
    /// <summary>Counts it.</summary>
    public void Record() {
        if (Outcome is null)
            WorkflowTelemetry.RecordStarted(Workflow);
        else
            WorkflowTelemetry.RecordEnded(Workflow, Outcome);
    }
}
