// ELMOD035: the statements join the Jobs module's own jobs table, which JobTables picks at run time from its two sets.
#pragma warning disable ELMOD035

using Elarion.Abstractions;
using Elarion.AmbientTenant;
using Elarion.Jobs;
using Elarion.Sql;
using Elarion.Workflows.Operations;

namespace Elarion.Workflows;

/// <summary>
/// What an operator's repair of a run did (spec 0083, FR-044): the records it deleted, from which place, and the run's
/// job as it stands when the repair reopened it.
/// </summary>
/// <param name="From">The name of the first record it deleted, or of the place it deleted from.</param>
/// <param name="Position">The place, from 1, it deleted from.</param>
/// <param name="Deleted">The names of the records it deleted, in their order.</param>
/// <param name="Queue">The run job's queue, for the wake-up after the commit.</param>
/// <param name="Reopened">The run's job as it waits again, when the run had ended; <see langword="null"/> for an open run.</param>
internal sealed record WorkflowRunRepair(
    string From,
    int Position,
    IReadOnlyList<string> Deleted,
    string Queue,
    JobChangeRow? Reopened);

/// <summary>
/// The repairs of a run an operator makes (spec 0083, FR-044): <c>workflows.runs.retryFrom</c> deletes the records from a
/// named step on and lets the run go on from there; <c>workflows.runs.acceptChange</c> deletes them from the place where a
/// stalled run stopped fitting its code. Both make the run due at once, reopening its job when it had ended.
/// </summary>
/// <remarks>
/// <para>
/// <b>No race with an advance.</b> A repair runs in the caller's unit of work, or a transaction of its own, and locks the
/// run's job row first, as a cancel and a signal lock it (an update lock on PostgreSQL, the one writer on SQLite). A run
/// whose job runs an advance is refused (<see cref="WorkflowOperationErrors.Advancing"/>): the advance holds its records in
/// memory and would write after them. A claim of a waiting run waits for the lock and then replays the repaired record.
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
/// <b>Reopening.</b> A failed, interrupted or cancelled run's job waits again, due now, with fresh attempts, as
/// <c>IJobs.RetryAsync</c> leaves a job; its advances go on counting. Only the latest run of its key is reopened, so a key
/// never has two open runs (FR-006). A succeeded run is not run again.
/// </para>
/// </remarks>
internal sealed class WorkflowRunRepairs(ISqlSession session, ISqlDatabase database, TimeProvider time,
    IServiceProvider services) {
    /// <summary>Deletes the records of the run from the record <paramref name="step"/> on, and lets the run go on.</summary>
    public Task<Result<WorkflowRunRepair>> RetryFromAsync(Guid runId, string step, CancellationToken ct) {
        return RepairAsync(runId, step, ct);
    }

    /// <summary>Lets a stalled run go on with the code from its first record that does not fit.</summary>
    public Task<Result<WorkflowRunRepair>> AcceptChangeAsync(Guid runId, CancellationToken ct) {
        return RepairAsync(runId, step: null, ct);
    }

    private async Task<Result<WorkflowRunRepair>> RepairAsync(Guid runId, string? step, CancellationToken ct) {
        var tenant = TenantLabel.Read(services);
        var now = time.GetUtcNow();
        await using var store = JobStores.Open(services, session, database, ownStore: false);
        Result<WorkflowRunRepair> repaired;
        if (store.Session.CurrentTransaction is not null) {
            repaired = await RepairInAsync(store.Session, store.Tables, runId, step, tenant, now, ct).ConfigureAwait(false);
        } else {
            await using var transaction = await store.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
            repaired = await RepairInAsync(transaction, store.Tables, runId, step, tenant, now, ct).ConfigureAwait(false);
            // A refusal changed nothing; the transaction rolls back when it is disposed.
            if (repaired.IsSuccess) await transaction.CommitAsync(ct).ConfigureAwait(false);
        }

        if (!repaired.IsSuccess) return repaired;

        // Due now, as a job that waits again: the same wake-up and, for a run that had ended, the same client event.
        var repair = repaired.Value;
        SqlJobs.EnqueuedAfterCommit(store.Session, store.Services, store.Key, repair.Queue, now);
        if (repair.Reopened is { } reopened)
            JobChangeFeed.AfterCommit(store.Session, store.Services, JobChange.Of(reopened, store.Key));
        return repaired;
    }

    private static async Task<Result<WorkflowRunRepair>> RepairInAsync(ISqlStatementSession on, JobTables tables, Guid runId,
        string? step, string? tenant, DateTimeOffset now, CancellationToken ct) {
        var ofTenant = tenant is null ? SqlStatement.Empty : new SqlStatement($" AND tenant_id = {tenant}");
        var run = await on.QueryFirstOrDefaultAsync<WorkflowRunRow>(
                $"""
                 SELECT {SqlStatement.Verbatim(WorkflowRunRowSqlMapper.Columns.All)} FROM elarion_workflow_runs
                 WHERE id = {runId}{ofTenant}
                 """,
                ct)
            .ConfigureAwait(false);
        var provider = await JobStatements.ProviderOfAsync(on, ct).ConfigureAwait(false);
        var job = run is null
            ? null
            : await on.QueryFirstOrDefaultAsync<WorkflowRunJob>(
                    $"SELECT id, state, queue FROM {tables.Jobs} WHERE id = {runId}{JobStatements.ForUpdate(provider)}", ct)
                .ConfigureAwait(false);
        if (run is null || job is null) return WorkflowOperationErrors.RunNotFound(runId);

        if (job.State == JobStates.Running)
            return AppError.Conflict(
                $"The run {runId} is advancing on a worker now, and its records are in that advance's hands. Try again "
                + "once the advance ended: it waits, stalls or ends within its step.", WorkflowOperationErrors.Advancing);

        var open = job.State == JobStates.Waiting;
        if (step is null && (!open || run.StalledOnUtc is null))
            return AppError.Conflict(
                $"The run {runId} is not stalled, so it has no change to accept: a run stalls when its recorded steps no "
                + "longer fit the code. To run it again from a step, use workflows.runs.retryFrom.",
                WorkflowOperationErrors.NotStalled);

        if (!open && job.State is not (JobStates.Failed or JobStates.Interrupted or JobStates.Cancelled))
            return AppError.Conflict(
                $"The run {runId} ended as {job.State}, and only a failed or cancelled run, or one that has not ended, is "
                + "run again from a step.", WorkflowOperationErrors.NotRetryable);

        if (!open && !run.Latest)
            return AppError.Conflict(
                $"The run {runId} is not the latest run of the key '{run.RunKey}': a newer run of the key was started "
                + "after it ended, and a key has one open run at a time. Repair the latest run of the key, or start a new "
                + "one.", WorkflowOperationErrors.NewerRun);

        var records = await on.QueryAsync<WorkflowStepRow>(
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

        // The jobs that steps among the deleted records ran as: one that has not ended still works for the step.
        var stepJobs = deleted.Select(static r => r.StepId).ToArray();
        if (stepJobs.Length > 0) {
            var jobs = await on.QueryAsync<WorkflowRunJob>(
                    $"SELECT id, state, queue FROM {tables.Jobs} WHERE parent_id = {runId} AND id IN {stepJobs}", ct)
                .ConfigureAwait(false);
            if (jobs.FirstOrDefault(static j => j.State is JobStates.Waiting or JobStates.Running) is { } busy)
                return AppError.Conflict(
                    $"The record '{deleted.First(r => r.StepId == busy.Id).Name}' of the run {runId} runs as the job "
                    + $"{busy.Id}, which has not ended ({busy.State}). Cancel the job or wait for its end, then repair the "
                    + "run.", WorkflowOperationErrors.StepJobOpen);

            // Ended: the record is the step's answer, and the step runs as a job of the same id when it runs again.
            if (jobs.Count > 0)
                await on.ExecuteAsync(
                        $"DELETE FROM {tables.Jobs} WHERE parent_id = {runId} AND id IN {stepJobs}", ct)
                    .ConfigureAwait(false);
        }

        await on.ExecuteAsync(
                $"DELETE FROM elarion_workflow_steps WHERE run_id = {runId} AND position >= {position}", ct)
            .ConfigureAwait(false);
        // The stall is over: the next advance replays the repaired record. A repair from a step clears the cancel and the
        // undo state, whose records it deleted; one from an undo keeps them and runs the undos again, as a cancelled run
        // with undo when it was cancelled.
        if (fromUndo)
            await on.ExecuteAsync(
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
            await on.ExecuteAsync(
                    $"""
                     UPDATE elarion_workflow_runs
                     SET stalled_on_utc = NULL, stall_reason = NULL, stall_build = NULL, stall_position = NULL,
                         cancel_mode = NULL, undoing = {false}, undo_incomplete = {false}
                     WHERE id = {runId}
                     """,
                    ct)
                .ConfigureAwait(false);

        JobChangeRow? reopened = null;
        if (open) {
            await on.ExecuteAsync(
                    $"""
                     UPDATE {tables.Jobs} SET due_on_utc = {now}, failures = 0, losses = 0, error = NULL
                     WHERE id = {runId} AND state = {JobStates.Waiting}
                     """,
                    ct)
                .ConfigureAwait(false);
        } else {
            // As IJobs.RetryAsync leaves a job: waiting, due now, with fresh attempts.
            reopened = await on.QueryFirstOrDefaultAsync<JobChangeRow>(
                    $"""
                     UPDATE {tables.Jobs}
                     SET state = {JobStates.Waiting}, due_on_utc = {now}, failures = 0, losses = 0, error = NULL,
                         ended_on_utc = NULL, cancel_requested = {false}, worker_id = NULL
                     WHERE id = {runId} AND state = {job.State}
                     RETURNING {JobChangeRow.Columns}
                     """,
                    ct)
                .ConfigureAwait(false);
        }

        return new WorkflowRunRepair(from, position, [.. deleted.Select(static r => r.Name)], job.Queue, reopened);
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
