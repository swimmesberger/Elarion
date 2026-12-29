using Elarion.Abstractions.Hosting;
using Elarion.Abstractions;
using Elarion.Abstractions.Jobs;
using Elarion.Abstractions.Pipeline;
using Elarion.Abstractions.Queues;
using Elarion.AmbientTenant;
using Elarion.Sql;
using Elarion.Workflows.Operations;

namespace Elarion.Workflows;

/// <summary>What an operator's repair of a run did (spec 0083, FR-044).</summary>
/// <param name="From">The name of the first record it deleted, or of the place it deleted from.</param>
/// <param name="Position">The place, from 1, it deleted from.</param>
/// <param name="Deleted">The names of the records it deleted, in their order.</param>
/// <param name="Reopened">Whether the run had ended and runs again.</param>
internal sealed record WorkflowRunRepair(string From, int Position, IReadOnlyList<string> Deleted, bool Reopened);

/// <summary>
/// The repairs of a run an operator makes (spec 0083, FR-044): <c>workflows.runs.retryFrom</c> deletes the records from a
/// named step on and lets the run go on from there; <c>workflows.runs.acceptChange</c> deletes them from the place where a
/// stalled run stopped fitting its code. Both make the run due at once, reopening it when it had ended.
/// </summary>
/// <remarks>
/// <para>
/// <b>No race with an advance.</b> A repair runs in the caller's unit of work, or one of its own, and locks the run's row
/// first, as a cancel and a signal do. A run that an advance has now is refused
/// (<see cref="WorkflowOperationErrors.Advancing"/>): the advance holds its records in memory and would write after them.
/// One that starts meanwhile waits for the lock and then replays the repaired record.
/// </para>
/// <para>
/// <b>What it deletes.</b> The records from the place on, the waits, delays and undos among them, in the order they ran;
/// the jobs that steps among them ran as, which have ended (a step's job that has not ended is refused,
/// <see cref="WorkflowOperationErrors.StepJobOpen"/>), so the step can run as a job of its id again; and the run's stall. A
/// record of a step whose undo ran and that the repair would keep is refused (<see cref="WorkflowOperationErrors.StepUndone"/>):
/// the run would go on as if the step's effect were there. A repair from an undo's record keeps the method's records and
/// runs that undo and the ones after it again.
/// </para>
/// <para>
/// <b>Reopening.</b> A failed or cancelled run runs again, due now, with fresh attempts; its advances go on counting. Only
/// the latest run of its key is reopened, so a key never has two open runs (FR-006). A succeeded run is not run again.
/// </para>
/// </remarks>
[UsesCapability(ElarionCapability.Workflows)]
internal sealed class WorkflowRunRepairs(ISqlSession session, IUnitOfWork unitOfWork, WorkflowRunStore runs,
    IQueueStore queue, IJobs jobs, IJobStore jobStore, IServiceProvider services) {
    /// <summary>Deletes the records of the run from the record <paramref name="step"/> on, and lets the run go on.</summary>
    public Task<Result<WorkflowRunRepair>> RetryFromAsync(Guid runId, string step, CancellationToken ct) {
        return RepairAsync(runId, step, ct);
    }

    /// <summary>Lets a stalled run go on with the code from its first record that does not fit.</summary>
    public Task<Result<WorkflowRunRepair>> AcceptChangeAsync(Guid runId, CancellationToken ct) {
        return RepairAsync(runId, step: null, ct);
    }

    private async Task<Result<WorkflowRunRepair>> RepairAsync(Guid runId, string? step, CancellationToken ct) {
        await TenantLabel.SaveCallersRowsAsync(services, ct).ConfigureAwait(false);
        await using var scope = await unitOfWork.BeginAsync(UnitOfWorkOptions.Default, ct).ConfigureAwait(false);
        var repaired = await RepairInAsync(runId, step, ct).ConfigureAwait(false);
        // A refusal changed nothing, and leaves a caller's transaction usable.
        await scope.CommitAsync(ct).ConfigureAwait(false);
        return repaired;
    }

    private async Task<Result<WorkflowRunRepair>> RepairInAsync(Guid runId, string? step, CancellationToken ct) {
        var locked = await runs.LockAsync(runId, ct).ConfigureAwait(false);
        var run = locked is null
            ? null
            : await session.QueryFirstOrDefaultAsync<WorkflowRunRow>(
                    $"""
                     SELECT {WorkflowRunRow.Columns} FROM elarion_workflow_runs
                     WHERE id = {runId}{TenantLabel.Matches(TenantLabel.Read(services))}
                     """,
                    ct)
                .ConfigureAwait(false);
        if (locked is null || run is null) return WorkflowOperationErrors.RunNotFound(runId);

        var messages = await runs.FindMessagesAsync(run.Workflow, runId, ct).ConfigureAwait(false);
        var open = locked.IsOpen;
        if (open && messages.Any(static message => message.State == MessageState.Running))
            return AppError.Conflict(
                $"The run {runId} is advancing on a worker now, and its records are in that advance's hands. Try again "
                + "once the advance ended: it waits, stalls or ends within its step.", WorkflowOperationErrors.Advancing);

        if (step is null && (!open || run.StalledOnUtc is null))
            return AppError.Conflict(
                $"The run {runId} is not stalled, so it has no change to accept: a run stalls when its recorded steps no "
                + "longer fit the code. To run it again from a step, use workflows.runs.retryFrom.",
                WorkflowOperationErrors.NotStalled);

        if (run.State == WorkflowRunStates.Succeeded)
            return AppError.Conflict(
                $"The run {runId} ended as {run.State}, and only a failed or cancelled run, or one that has not ended, is "
                + "run again from a step.", WorkflowOperationErrors.NotRetryable);

        if (!open && !run.Latest)
            return AppError.Conflict(
                $"The run {runId} is not the latest run of the key '{run.RunKey}': a newer run of the key was started "
                + "after it ended, and a key has one open run at a time. Repair the latest run of the key, or start a new "
                + "one.", WorkflowOperationErrors.NewerRun);

        var records = await session.QueryAsync<WorkflowStepRow>(
                $"SELECT {WorkflowStepRow.Columns} FROM elarion_workflow_steps WHERE run_id = {runId} ORDER BY position",
                ct)
            .ConfigureAwait(false);
        int position;
        if (step is not null) {
            if (records.FirstOrDefault(r => string.Equals(r.Name, step, StringComparison.Ordinal)) is not { } named)
                return AppError.NotFound(
                    $"The run {runId} has no record named '{step}'. Its records are "
                    + (records.Count == 0 ? "none." : string.Join(", ", records.Select(static r => $"'{r.Name}'")) + "."),
                    WorkflowOperationErrors.StepNotFound);

            position = named.Position;
        } else if (run.StallPosition is { } stalledAt) {
            position = stalledAt;
        } else {
            return AppError.Conflict(
                $"The stall of the run {runId} does not say where the run stopped fitting its code: it was written by a "
                + "version before the place was kept. Let a node of the current build replay the run once, or run it again "
                + "from a step with workflows.runs.retryFrom.", WorkflowOperationErrors.NotStalled);
        }

        var deleted = records.Where(r => r.Position >= position).ToList();
        var from = deleted.Count > 0 ? deleted[0].Name : $"#{position}";
        var fromUndo = deleted.Count > 0 && deleted[0].Name.StartsWith(WorkflowRun.UndoMark, StringComparison.Ordinal);
        if (!fromUndo && UndoneAndKept(records, deleted, position) is { } undone)
            return AppError.Conflict(
                $"The undo of the step '{undone.Name}' ran, and a repair from '{from}' would keep the step's record: the run "
                + $"would go on as if the step's effect were there. Run it again from '{undone.Name}', or from a step before "
                + "it.", WorkflowOperationErrors.StepUndone);

        // The end of a step's job writes the step's record, so only a record that waits has a job that has not ended.
        if (deleted.FirstOrDefault(static r => r is { State: WorkflowStepStates.Waiting, UntilOnUtc: null }) is { } busy
            && await jobs.GetAsync(busy.StepId, ct).ConfigureAwait(false) is { State: JobState.Waiting or JobState.Running } job)
            return AppError.Conflict(
                $"The record '{busy.Name}' of the run {runId} runs as the job {job.Id}, which has not ended "
                + $"({(job.State == JobState.Waiting ? "waiting" : "running")}). Cancel the job or wait for its end, then "
                + "repair the run.", WorkflowOperationErrors.StepJobOpen);

        // Ended: the record is the step's answer, and the step runs as a job of the same id when it runs again.
        if (deleted.Count > 0)
            await jobStore.DeleteEndedAsync([.. deleted.Select(static r => r.StepId)], ct).ConfigureAwait(false);

        await session.ExecuteAsync(
                $"DELETE FROM elarion_workflow_steps WHERE run_id = {runId} AND position >= {position}", ct)
            .ConfigureAwait(false);
        // The stall is over: the next advance replays the repaired record. A repair from a step clears the cancel and the
        // undo state, whose records it deleted; one from an undo keeps them and runs the undos again, as a cancelled run
        // with undo when it was cancelled.
        if (fromUndo)
            await session.ExecuteAsync(
                    $"""
                     UPDATE elarion_workflow_runs
                     SET stalled_on_utc = NULL, stall_reason = NULL, stall_build = NULL, stall_position = NULL,
                         undo_incomplete = {false},
                         cancel_mode = CASE WHEN cancel_mode IS NULL THEN NULL ELSE {WorkflowCancelModes.Undo} END
                     WHERE id = {runId}
                     """,
                    ct)
                .ConfigureAwait(false);
        else
            await session.ExecuteAsync(
                    $"""
                     UPDATE elarion_workflow_runs
                     SET stalled_on_utc = NULL, stall_reason = NULL, stall_build = NULL, stall_position = NULL,
                         cancel_mode = NULL, undoing = {false}, undo_incomplete = {false}
                     WHERE id = {runId}
                     """,
                    ct)
                .ConfigureAwait(false);

        await session.ExecuteAsync(
                $"""
                 UPDATE elarion_workflow_runs SET state = {WorkflowRunStates.Running}, ended_on_utc = NULL, error = NULL
                 WHERE id = {runId}
                 """,
                ct)
            .ConfigureAwait(false);
        // A new message has every attempt left.
        foreach (var message in messages) await queue.CancelAsync(message.Id, ct).ConfigureAwait(false);
        await runs.WakeAsync(locked, ct).ConfigureAwait(false);
        return new WorkflowRunRepair(from, position, [.. deleted.Select(static r => r.Name)], Reopened: !open);
    }

    // The earliest step that the repair would keep while it deletes the record of its undo.
    private static WorkflowStepRow? UndoneAndKept(List<WorkflowStepRow> records, List<WorkflowStepRow> deleted, int position) {
        WorkflowStepRow? earliest = null;
        foreach (var undo in deleted) {
            if (!undo.Name.StartsWith(WorkflowRun.UndoMark, StringComparison.Ordinal)) continue;

            var stepName = undo.Name[WorkflowRun.UndoMark.Length..];
            var kept = records.FirstOrDefault(r => r.Position < position && string.Equals(r.Name, stepName, StringComparison.Ordinal));
            if (kept is not null && (earliest is null || kept.Position < earliest.Position)) earliest = kept;
        }

        return earliest;
    }
}
