using System.Globalization;
using System.Text;
using Elarion.Abstractions;
using Elarion.Abstractions.Jobs;
using Elarion.Abstractions.Workflows;
using Elarion.Sql;
using Elarion.StoredErrorJson;
using Microsoft.Extensions.DependencyInjection;

namespace Elarion.Workflows;

/// <summary>
/// The end of a job a step runs as (spec 0083, FR-012): its answer, or what ended it, is written into the step's waiting
/// record, and the run is made to go on, in the transaction that ends the job. So the run never reads the job, and an
/// answer is there exactly when the job has ended.
/// </summary>
internal sealed class WorkflowStepJobs(TimeProvider time) : IJobEndObserver {
    /// <inheritdoc />
    public async ValueTask EndedAsync(IServiceProvider services, JobEnd end, CancellationToken ct) {
        var session = services.GetRequiredService<ISqlSession>();
        var runs = services.GetRequiredService<WorkflowRunStore>();
        // The parent of another package's job is no run; an ended run records nothing more.
        if (await runs.LockAsync(end.ParentId, ct).ConfigureAwait(false) is not { IsOpen: true } run) return;

        var waiting = await session.QueryFirstOrDefaultAsync<WorkflowStepRow>(
                $"""
                 SELECT {WorkflowStepRow.Columns} FROM elarion_workflow_steps
                 WHERE run_id = {run.Id} AND step_id = {end.Id} AND state = {WorkflowStepStates.Waiting}
                 """, ct)
            .ConfigureAwait(false);
        if (waiting is null) return;

        var answered = Answered(waiting, end) with { EndedOnUtc = time.GetUtcNow() };
        await session.ExecuteAsync(
                $"""
                 UPDATE elarion_workflow_steps
                 SET state = {answered.State}, answer = {answered.Answer}, error = {answered.Error},
                     ended_on_utc = {answered.EndedOnUtc}
                 WHERE run_id = {run.Id} AND position = {answered.Position}
                 """, ct)
            .ConfigureAwait(false);
        await runs.WakeAsync(run, ct).ConfigureAwait(false);
        Tell(services, session, run, answered);
    }

    private static WorkflowStepRow Answered(WorkflowStepRow waiting, JobEnd end) {
        if (end.State == JobState.Succeeded) {
            var size = end.Answer is null ? 0 : Encoding.UTF8.GetByteCount(end.Answer);
            if (size <= IWorkflowRun.MaxAnswerBytes) return waiting with { State = WorkflowStepStates.Succeeded, Answer = end.Answer };

            return Failed(waiting, AppError.Internal(
                $"The answer of the step '{waiting.Name}' is {size.ToString("N0", CultureInfo.InvariantCulture)} bytes as JSON, "
                + $"over the limit of {IWorkflowRun.MaxAnswerBytes.ToString("N0", CultureInfo.InvariantCulture)} bytes "
                + "(1 MB) a recorded answer has; it was not recorded. Put a large result into blob storage, and let the "
                + "step answer its reference.", WorkflowErrors.AnswerTooLarge));
        }

        return Failed(waiting, end.State switch {
            JobState.Cancelled => AppError.Conflict(
                $"The job '{end.Name}' ({end.Id}) of the step '{waiting.Name}' was cancelled.", WorkflowErrors.StepCancelled),
            JobState.Superseded => AppError.Conflict(
                $"The job '{end.Name}' ({end.Id}) of the step '{waiting.Name}' was superseded by a newer job of its key.",
                WorkflowErrors.StepSuperseded),
            _ => end.Error ?? AppError.Internal($"The job '{end.Name}' ({end.Id}) of the step '{waiting.Name}' failed.")
        });
    }

    private static WorkflowStepRow Failed(WorkflowStepRow waiting, AppError error) {
        return waiting with { State = WorkflowStepStates.Failed, Answer = null, Error = StoredError.Write(error) };
    }

    // FR-046, FR-048: the client event and the count of the step's end, once it committed; the span is of its writing.
    private static void Tell(IServiceProvider services, ISqlSession session, WorkflowRunHead run, WorkflowStepRow step) {
        if (services.GetService<WorkflowChangeFeed>() is { IsActive: true } changes) {
            var (tenant, noTenant) = WorkflowRunStore.AudienceOf(services, run.TenantId);
            WorkflowsCommitted.AfterCommit(session, services, changes, new WorkflowChange(run.Id, run.Workflow, step.Name,
                step.Position, WorkflowStepStates.Of(step.State), tenant, noTenant));
        }

        var name = services.GetRequiredService<WorkflowCatalog>().CurrentName(run.Workflow);
        var kind = step.Name.StartsWith(WorkflowRun.UndoMark, StringComparison.Ordinal)
            ? WorkflowTelemetry.UndoKind
            : WorkflowTelemetry.JobKind;
        var failed = step.State == WorkflowStepStates.Failed;
        WorkflowTelemetry.EndStep(WorkflowTelemetry.StartStep(kind, name, run.Id, step.Name, step.Position), kind, name,
            failed ? WorkflowTelemetry.Failed : WorkflowTelemetry.Succeeded, failed ? StoredError.Read(step.Error)?.Message : null);
    }
}
