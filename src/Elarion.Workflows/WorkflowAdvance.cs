using System.Runtime.ExceptionServices;
using Elarion.Abstractions;
using Elarion.Abstractions.Pipeline;
using Elarion.Abstractions.Serialization;
using Elarion.Abstractions.Workflows;
using Elarion.Jobs;
using Elarion.Pipeline;
using Elarion.Sql;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Elarion.Workflows;

/// <summary>
/// One advance of a workflow run (spec 0083): the dispatch of the run's job. It reads the run's row and its records,
/// calls the method from its start with a <see cref="WorkflowRun"/>, and answers what the job store does next.
/// </summary>
/// <remarks>
/// <para>
/// <b>Replay.</b> Every advance calls the method from its start. A step of a name the run has a record of answers it; the
/// first step without a record runs its handler, is recorded, and the method goes on in the same advance: ending the
/// advance after a step would only add a claim and a replay per step. An advance of N new steps costs one claim.
/// </para>
/// <para>
/// <b>Waiting for a job (FR-012, FR-022).</b> A step whose handler is a <c>[Job]</c> runs as that job: the advance enqueues
/// it with a waiting record, abandons the method and ends with the run's job waiting for it (<see cref="JobRun.WaitFor"/>),
/// not due and outside its queue's limit. The job's end makes the run due again, and the next advance records the job's
/// answer and goes on.
/// </para>
/// <para>
/// <b>Ending.</b> A success ends the job as succeeded, an error as failed for good (FR-024). A step that suspends the run
/// (a failure that trying again may change, an exception, a rule of workflows broken) ends the advance where the method
/// stands: the method's task never completes, nothing keeps it, and the garbage collector takes its state machine. An
/// exception of the method is thrown to the worker, which tries the advance again (FR-029).
/// </para>
/// <para>
/// <b>Stalling (FR-030 to FR-032).</b> A method that asks for something new while a record was not asked for, or meets a
/// recorded answer it cannot read, no longer fits its record: the run stalls. Its row keeps the reason and this node's
/// build (<see cref="WorkflowBuild"/>), and its job waits, due at no time, without a failed attempt and without an undo.
/// A node of another build makes it due when its worker starts (<see cref="WorkflowStallSweep"/>); an advance that fits
/// clears the stall and goes on.
/// </para>
/// <para>
/// <b>The test host's check (FR-041).</b> On a test's drain the method is called a second time after the advance, against
/// the run's whole record, answered from the stored JSON alone: it must ask for exactly the recorded steps, in their order.
/// A difference fails the run with <see cref="WorkflowErrors.ReplayDiffers"/>, which the drain throws; on a drain a run
/// that no longer fits fails instead of stalling.
/// </para>
/// </remarks>
internal sealed class WorkflowAdvance(
    IServiceProvider services,
    ISqlSession session,
    JobRun job,
    IElarionJsonSerialization json,
    ILogger<WorkflowAdvance>? logger = null) {
    private readonly ILogger _logger = logger ?? (ILogger)NullLogger.Instance;

    // Whether this advance stalled the run (FR-030), for its outcome (FR-048).
    private bool _stalled;

    /// <summary>Advances the run of the scope's job, and answers the error the job ends or waits with, or none.</summary>
    /// <remarks>
    /// FR-048: the advance is a span under the attempt of the run's job, which is a child of the start's trace context, and
    /// is counted by its outcome; without a listener the advance runs as it is, with nothing of the instrumentation.
    /// </remarks>
    public ValueTask<AppError?> RunAsync(WorkflowDescriptor workflow, object input, CancellationToken ct) {
        return WorkflowTelemetry.Source.HasListeners() || WorkflowTelemetry.Advances.Enabled
            ? RunObservedAsync(workflow, input, ct)
            : RunCoreAsync(workflow, input, ct);
    }

    private async ValueTask<AppError?> RunObservedAsync(WorkflowDescriptor workflow, object input, CancellationToken ct) {
        using var activity = WorkflowTelemetry.StartAdvance(workflow.Name, job.RunJobId ?? Guid.Empty, job.Attempt);
        AppError? error;
        try {
            error = await RunCoreAsync(workflow, input, ct).ConfigureAwait(false);
        }
        catch (Exception ex) {
            WorkflowTelemetry.EndAdvance(activity, workflow.Name, WorkflowTelemetry.Error, ex.Message);
            throw;
        }

        var outcome = _stalled ? WorkflowTelemetry.StalledOutcome
            : error is null ? job.Wait is null ? WorkflowTelemetry.Succeeded : WorkflowTelemetry.Waiting
            : job.EndsCancelled ? WorkflowTelemetry.Cancelled
            : job.FailsForGood ? WorkflowTelemetry.Failed
            : WorkflowTelemetry.Retry;
        WorkflowTelemetry.EndAdvance(activity, workflow.Name, outcome, error?.Message);
        return error;
    }

    private async ValueTask<AppError?> RunCoreAsync(WorkflowDescriptor workflow, object input, CancellationToken ct) {
        // A run works on behalf of the application, as a job does (ADR-0141).
        using var call = ApplicationCall.Begin();
        var runId = job.RunJobId
                    ?? throw new InvalidOperationException("A workflow run advances only as a job of the job store.");
        var run = await session.QueryFirstOrDefaultAsync<WorkflowRunRow>(
                $"SELECT {SqlStatement.Verbatim(WorkflowRunRowSqlMapper.Columns.All)} FROM elarion_workflow_runs WHERE id = {runId}",
                ct)
            .ConfigureAwait(false);
        if (run is null) {
            job.FailsForGood = true;
            return AppError.Internal(
                $"The job {runId} of the workflow '{workflow.Name}' has no run row: it was not started by IWorkflows, or "
                + "its row was deleted. Start the workflow with IWorkflows.StartAsync.", "workflow.run_missing");
        }

        // FR-028: a run cancelled without undo ends at its next advance, without its method.
        if (run.CancelMode == WorkflowCancelModes.End)
            return await EndCancelledAsync(workflow, runId, undone: false, wasUndoing: false).ConfigureAwait(false);

        var records = await session.QueryAsync<WorkflowStepRow>(
                $"SELECT {WorkflowStepRow.Columns} FROM elarion_workflow_steps WHERE run_id = {runId} ORDER BY position",
                ct)
            .ConfigureAwait(false);
        var context = new WorkflowRunContext(services, session, job, json, _logger, workflow, run, records, ct);
        var mode = run.CancelMode == WorkflowCancelModes.Undo ? WorkflowRunMode.Cancel : WorkflowRunMode.Live;

        var live = new WorkflowRun(context, mode);
        var end = await DriveAsync(workflow, input, live).ConfigureAwait(false);
        // FR-026: an error the method returns takes the steps back, last first; so does a cancel with undo (FR-028). An
        // exception (FR-029), a broken rule of workflows and a run that no longer fits its record run no undo.
        if (Undoes(mode, end)) {
            if (live.HasUndos && !run.Undoing)
                await session.ExecuteAsync($"UPDATE elarion_workflow_runs SET undoing = {true} WHERE id = {runId}", ct)
                    .ConfigureAwait(false);
            // Every undo done: a cancelled run ends as cancelled, any other with the method's error. An undo that failed
            // for good ends it with an error that names the undo, and the method's error too.
            var methodError = end.Kind == WorkflowRunEndKind.Completed && !end.Result.IsSuccess ? end.Result.Error : null;
            end = await live.RunUndosAsync().ConfigureAwait(false) switch {
                null => mode == WorkflowRunMode.Cancel ? WorkflowRunEnd.Cancelled : end,
                { Kind: WorkflowRunEndKind.UndoFailed, Error: { } undoError } when methodError is not null =>
                    WorkflowRunEnd.UndoFailed(AppError.Create(undoError.Kind,
                        $"{undoError.Message} The run failed with: {methodError.Message}", undoError.Code)),
                var undone => undone
            };
        }

        if (job.IsTestDrain && end.Kind is WorkflowRunEndKind.Completed or WorkflowRunEndKind.Retry or WorkflowRunEndKind.Thrown
                or WorkflowRunEndKind.Wait or WorkflowRunEndKind.Cancelled or WorkflowRunEndKind.UndoFailed) {
            var check = new WorkflowRun(context, WorkflowRunMode.Check);
            var checkEnd = await DriveAsync(workflow, input, check).ConfigureAwait(false);
            var complete = checkEnd.Kind == WorkflowRunEndKind.Completed;
            // The undo records follow the method's: the check asks for them as the live advance did, and the record is
            // complete when every undo answered from it.
            if (check.HasUndos && Undoes(mode, checkEnd)) {
                var undone = await check.RunUndosAsync().ConfigureAwait(false);
                complete = undone is null || undone.Kind == WorkflowRunEndKind.UndoFailed;
                if (undone is not null) checkEnd = undone;
            }

            if (complete && checkEnd.Kind != WorkflowRunEndKind.Differs && check.Asked < context.Records.Count)
                checkEnd = WorkflowRunErrors.Differs(context, check.Asked + 1, asked: null,
                    recorded: context.Records[check.Asked].Name);
            if (checkEnd.Kind == WorkflowRunEndKind.Differs) end = checkEnd;
        }

        // FR-030, FR-031: a run that no longer fits its record stalls, outside a test, whose drain fails it (FR-041). An
        // advance that fits clears an earlier stall; one that threw tells nothing about the fit.
        if (end.Kind == WorkflowRunEndKind.Differs && !job.IsTestDrain) {
            if (!await StallAsync(workflow, run, end.Mismatch!, records).ConfigureAwait(false))
                end = WorkflowRunEnd.StopRequested;
        } else if (run.StalledOnUtc is not null && end.Kind != WorkflowRunEndKind.Thrown) {
            await ClearStallAsync(runId).ConfigureAwait(false);
        }

        // A request to stop (FR-028) seen by a hold of the run's job, or the advance's token cancelled by it, which a step
        // may answer with an exception or a failure: the cancel's choice decides; without one, the job itself was cancelled
        // (IJobs.CancelAsync), or the node shuts down, which the worker tells apart.
        if (end.Kind == WorkflowRunEndKind.StopRequested
            || (end.Kind is WorkflowRunEndKind.Thrown or WorkflowRunEndKind.Retry && ct.IsCancellationRequested)) {
            var cancel = await session.QueryValueOrDefaultAsync<string?>(
                    $"SELECT cancel_mode FROM elarion_workflow_runs WHERE id = {runId}", CancellationToken.None)
                .ConfigureAwait(false);
            if (cancel == WorkflowCancelModes.Undo) {
                // The next advance runs the undos, with a token no request cancels.
                job.WaitFor(new JobWait(Now()));
                return null;
            }

            if (cancel == WorkflowCancelModes.End || end.Kind == WorkflowRunEndKind.StopRequested)
                return await EndCancelledAsync(workflow, runId, undone: false, wasUndoing: live.IsUndoing)
                    .ConfigureAwait(false);
        }

        switch (end.Kind) {
            case WorkflowRunEndKind.Completed:
                if (end.Result.IsSuccess) return null;
                // The method's decision: not tried again (FR-024).
                job.FailsForGood = true;
                return end.Result.Error;
            case WorkflowRunEndKind.Cancelled:
                return await EndCancelledAsync(workflow, runId, undone: live.HasUndos, wasUndoing: false)
                    .ConfigureAwait(false);
            case WorkflowRunEndKind.UndoFailed:
                // FR-027: the remaining undos do not run, and the run's state says that its undo is incomplete.
                await session.ExecuteAsync(
                        $"UPDATE elarion_workflow_runs SET undo_incomplete = {true} WHERE id = {runId}", CancellationToken.None)
                    .ConfigureAwait(false);
                if (mode == WorkflowRunMode.Cancel)
                    job.EndsCancelled = true;
                else
                    job.FailsForGood = true;
                return end.Error;
            case WorkflowRunEndKind.Thrown:
                end.Exception!.Throw();
                return null;
            case WorkflowRunEndKind.Retry:
                return end.Error;
            case WorkflowRunEndKind.Wait:
                // FR-022: the run's job waits, holding nothing, until its step's job ends, a signal arrives or its time
                // comes; or until someone cancels it otherwise than the advance knew (FR-028).
                job.WaitFor(new WorkflowWait(end.WaitsFor!, runId, run.CancelMode));
                return null;
            case WorkflowRunEndKind.Differs:
                // Stalled above, and waits (FR-030); a test fails at once (FR-041).
                if (!job.IsTestDrain) return null;

                job.FailsForGood = true;
                return end.Error;
            default:
                job.FailsForGood = true;
                return end.Error;
        }
    }

    // FR-026, FR-028: the undos run when the method returned an error, and in a cancelled run when the method returned or
    // reached what the run has not done.
    internal static bool Undoes(WorkflowRunMode mode, WorkflowRunEnd end) {
        return end.Kind switch {
            WorkflowRunEndKind.Completed => mode == WorkflowRunMode.Cancel || !end.Result.IsSuccess,
            WorkflowRunEndKind.Stop => mode == WorkflowRunMode.Cancel,
            _ => false
        };
    }

    // FR-028: the run ends as cancelled. An undo that had begun and is cut off by a cancel without undo did not complete.
    private async ValueTask<AppError> EndCancelledAsync(WorkflowDescriptor workflow, Guid runId, bool undone,
        bool wasUndoing) {
        if (wasUndoing)
            await session.ExecuteAsync($"UPDATE elarion_workflow_runs SET undo_incomplete = {true} WHERE id = {runId}",
                    CancellationToken.None)
                .ConfigureAwait(false);
        else if (!undone)
            await session.ExecuteAsync(
                    $"""
                     UPDATE elarion_workflow_runs SET undo_incomplete = undoing
                     WHERE id = {runId} AND cancel_mode = {WorkflowCancelModes.End}
                     """,
                    CancellationToken.None)
                .ConfigureAwait(false);
        job.EndsCancelled = true;
        return AppError.Conflict(
            undone
                ? $"The run {runId} of the workflow '{workflow.Name}' was cancelled; the undos of its steps ran."
                : $"The run {runId} of the workflow '{workflow.Name}' was cancelled.", WorkflowErrors.Cancelled);
    }

    private DateTimeOffset Now() {
        return services.GetService<TimeProvider>()?.GetUtcNow() ?? DateTimeOffset.UtcNow;
    }

    // FR-030 to FR-032: the run stalls. It does not fail, runs no undo and holds nothing: its job waits, not due, until a
    // node of another build makes it due (WorkflowStallSweep), a signal or its step's job wakes it, or it is cancelled. The
    // row keeps the reason, the time it first stalled for it, and this build, behind the hold of the run's job, so a node
    // that lost the run writes nothing. A stall for the reason the row has already is logged at debug only: a node of the
    // build that stalled the run, woken again, adds no warning. Answers false when the run was asked to stop instead.
    private async ValueTask<bool> StallAsync(WorkflowDescriptor workflow, WorkflowRunRow run, WorkflowMismatch mismatch,
        List<WorkflowStepRow> records) {
        var build = services.GetRequiredService<WorkflowBuild>().Id;
        // FR-044: where accepting the change deletes from. Records are found by name, so the record the method did not ask
        // for can come before the place where it asked for something new; the earlier of the two is the first that does
        // not fit.
        var position = mismatch.Position;
        foreach (var record in records)
            if (string.Equals(record.Name, mismatch.Recorded, StringComparison.Ordinal) && record.Position < position)
                position = record.Position;
        var again = string.Equals(run.StallReason, mismatch.Reason, StringComparison.Ordinal);
        var since = again && run.StalledOnUtc is { } stalled ? stalled : Now();
        await using (var scope = await services.GetRequiredService<IUnitOfWork>().BeginAsync(default, CancellationToken.None)
                         .ConfigureAwait(false)) {
            if (await job.HoldAsync(CancellationToken.None).ConfigureAwait(false)) {
                await scope.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
                return false;
            }

            await session.ExecuteAsync(
                    $"""
                     UPDATE elarion_workflow_runs SET stalled_on_utc = {since}, stall_reason = {mismatch.Reason},
                         stall_build = {build}, stall_position = {position}
                     WHERE id = {run.Id}
                     """,
                    CancellationToken.None)
                .ConfigureAwait(false);
            await scope.CommitAsync(CancellationToken.None).ConfigureAwait(false);
        }

        _stalled = true;
        // FR-048: a run that stalls for a reason it had not stalled for counts once; a stall again for it counts nothing.
        if (!again) WorkflowTelemetry.RecordStalled(workflow.Name);
        if (again)
            _logger.LogDebug("The workflow run {RunId} ({Workflow}) is still stalled on build {Build}: {Reason}", run.Id,
                workflow.Name, build, mismatch.Reason);
        else
            _logger.LogWarning(
                "The workflow run {RunId} ({Workflow}) stalled: its code no longer fits its record. {Reason} It waits, did "
                + "not fail and ran no undo, and goes on by itself when a node of a build that fits its record starts. Deploy "
                + "a version whose steps fit, or keep the old steps and give the new flow a new workflow name.", run.Id,
                workflow.Name, mismatch.Reason);

        // Due at no time; a cancel the advance did not know makes it due at once (FR-028).
        job.WaitFor(new WorkflowWait(new JobWait(JobStatements.NotDue), run.Id, run.CancelMode));
        return true;
    }

    // FR-032: the run fits its record again; its stall is over. Behind the hold of the run's job, as the stall was written.
    private async ValueTask ClearStallAsync(Guid runId) {
        await using (var scope = await services.GetRequiredService<IUnitOfWork>().BeginAsync(default, CancellationToken.None)
                         .ConfigureAwait(false)) {
            await job.HoldAsync(CancellationToken.None).ConfigureAwait(false);
            await session.ExecuteAsync(
                    $"""
                     UPDATE elarion_workflow_runs
                     SET stalled_on_utc = NULL, stall_reason = NULL, stall_build = NULL, stall_position = NULL
                     WHERE id = {runId}
                     """,
                    CancellationToken.None)
                .ConfigureAwait(false);
            await scope.CommitAsync(CancellationToken.None).ConfigureAwait(false);
        }

        _logger.LogInformation("The workflow run {RunId} fits its record again and goes on.", runId);
    }

    // Calls the method until it returns or a step suspends the run. A suspended method awaits a task that never
    // completes and that nothing references: its state machine is left to the garbage collector.
    internal static async Task<WorkflowRunEnd> DriveAsync(WorkflowDescriptor workflow, object input, WorkflowRun run) {
        ValueTask<Result> pending;
        try {
            pending = workflow.RunAsync(input, run);
        }
        catch (Exception ex) {
            return run.Suspension ?? WorkflowRunEnd.Thrown(ex);
        }

        if (!pending.IsCompleted) {
            var task = pending.AsTask();
            await Task.WhenAny(task, run.Suspended).ConfigureAwait(false);
            if (run.Suspension is { } suspended) return suspended;

            pending = new ValueTask<Result>(task);
        }

        if (run.Suspension is { } stopped) return stopped;

        try {
            return WorkflowRunEnd.Completed(await pending.ConfigureAwait(false));
        }
        catch (Exception ex) {
            return run.Suspension ?? WorkflowRunEnd.Thrown(ex);
        }
    }
}

/// <summary>What one advance shares between its live pass and the test host's check: the run, its records, its services.</summary>
internal sealed class WorkflowRunContext {
    private readonly Dictionary<string, WorkflowStepRow> _byName = new(StringComparer.Ordinal);

    public WorkflowRunContext(IServiceProvider services, ISqlSession session, JobRun job, IElarionJsonSerialization json,
        ILogger logger, WorkflowDescriptor workflow, WorkflowRunRow run, List<WorkflowStepRow> records, CancellationToken ct) {
        Services = services;
        Session = session;
        Job = job;
        Json = json;
        Logger = logger;
        Workflow = workflow;
        Run = run;
        Records = records;
        Token = ct;
        foreach (var record in records) _byName[record.Name] = record;
        // FR-046: the starts and ends of the run's steps, told to the tenant the run belongs to.
        if (services.GetService<WorkflowChangeFeed>() is { IsActive: true } changes) {
            _changes = changes;
            _audience = JobChange.Audience(SqlJobs.StoreKeyOf(services), run.TenantId);
        }
    }

    private readonly WorkflowChangeFeed? _changes;
    private readonly (string? Tenant, bool NoTenant) _audience;

    public IServiceProvider Services { get; }

    public ISqlSession Session { get; }

    public JobRun Job { get; }

    public IElarionJsonSerialization Json { get; }

    public ILogger Logger { get; }

    public WorkflowDescriptor Workflow { get; }

    public WorkflowRunRow Run { get; }

    /// <summary>The records, in the order the steps ran; a step recorded in this advance is added.</summary>
    public List<WorkflowStepRow> Records { get; }

    public CancellationToken Token { get; }

    public IUnitOfWork UnitOfWork => Services.GetRequiredService<IUnitOfWork>();

    public IHandlerSender Sender => Services.GetRequiredService<IHandlerSender>();

    public AfterCommitWork? AfterCommit => Services.GetService<AfterCommitWork>();

    public TransactionOptions TransactionOptions => Services.GetService<TransactionOptions>() ?? TransactionOptions.Default;

    public IUnitOfWorkFailureTranslator[] Translators => [.. Services.GetServices<IUnitOfWorkFailureTranslator>()];

    public IConcurrencyFailureClassifier[] Classifiers => [.. Services.GetServices<IConcurrencyFailureClassifier>()];

    public bool TryGetRecord(string name, out WorkflowStepRow record) {
        return _byName.TryGetValue(name, out record!);
    }

    /// <summary>A record the advance wrote and committed: the step began to wait, or ended (FR-046).</summary>
    public void Add(WorkflowStepRow record) {
        Records.Add(record);
        _byName[record.Name] = record;
        Changed(record.Name, record.Position, record.State);
    }

    /// <summary>
    /// Puts the answered record of a step that waited, for its job, a signal or a time, in the place of its waiting record
    /// (FR-012), once it committed: the step ended (FR-046).
    /// </summary>
    public void Replace(WorkflowStepRow record) {
        var index = Records.FindIndex(r => r.Name == record.Name);
        Records[index] = record;
        _byName[record.Name] = record;
        Changed(record.Name, record.Position, record.State);
    }

    /// <summary>A step whose handler runs in the advance starts (FR-046): told before the handler runs.</summary>
    public void Started(string name, int position) {
        Changed(name, position, state: null);
    }

    // A start is told at once: it is a hint that says nothing ended. An end is told once its record committed: at once
    // when the record's own unit of work committed it, or when the transaction it was written in commits; a rollback
    // tells nothing.
    private void Changed(string name, int position, string? state) {
        if (_changes is not { } changes) return;

        var change = new WorkflowChange(Run.Id, Run.Workflow, name, position,
            state is null ? null : WorkflowStepStates.Of(state), _audience.Tenant, _audience.NoTenant);
        if (state is null)
            changes.Changed(change);
        else
            WorkflowsCommitted.AfterCommit(Session, Services, changes, change);
    }
}

/// <summary>How an advance's call of the method ended.</summary>
internal enum WorkflowRunEndKind {
    /// <summary>The method returned.</summary>
    Completed,

    /// <summary>A step failed in a way trying again may change: the advance waits for its next attempt.</summary>
    Retry,

    /// <summary>The method, or a step's handler before the last attempt, threw; the worker tries the advance again.</summary>
    Thrown,

    /// <summary>The run broke a rule of workflows: it ends as failed.</summary>
    Fail,

    /// <summary>
    /// The method asked for steps that differ from the record, or met a recorded answer it cannot read: the run stalls
    /// (FR-030, FR-031), and a test's drain fails it (FR-041).
    /// </summary>
    Differs,

    /// <summary>
    /// The test host's check reached the end of the record; or a cancelled run's method reached what the run has not done
    /// (FR-028).
    /// </summary>
    Stop,

    /// <summary>A hold of the run's job found that someone asked it to stop (FR-028): no further step is sent.</summary>
    StopRequested,

    /// <summary>A cancelled run's undos completed (FR-028): the run ends as cancelled.</summary>
    Cancelled,

    /// <summary>An undo failed for good (FR-027): the remaining undos do not run, and the run ends with its undo incomplete.</summary>
    UndoFailed,

    /// <summary>
    /// A step runs as a job that has not ended (FR-012), a wait has no signal yet (FR-018), or a delay has not passed
    /// (FR-021): the run waits.
    /// </summary>
    Wait
}

/// <summary>The end of an advance's call of the method.</summary>
internal sealed record WorkflowRunEnd(WorkflowRunEndKind Kind, Result Result, AppError? Error, ExceptionDispatchInfo? Exception) {
    /// <summary>What the run waits for, for <see cref="WorkflowRunEndKind.Wait"/>: its step's job, a signal or a time.</summary>
    public JobWait? WaitsFor { get; private init; }

    /// <summary>Where the code no longer fits the record, for <see cref="WorkflowRunEndKind.Differs"/>.</summary>
    public WorkflowMismatch? Mismatch { get; private init; }

    public static WorkflowRunEnd Completed(Result result) => new(WorkflowRunEndKind.Completed, result, null, null);

    public static WorkflowRunEnd Wait(JobWait wait) => new(WorkflowRunEndKind.Wait, default, null, null) { WaitsFor = wait };

    public static WorkflowRunEnd Retry(AppError error) => new(WorkflowRunEndKind.Retry, default, error, null);

    public static WorkflowRunEnd Thrown(Exception exception) =>
        new(WorkflowRunEndKind.Thrown, default, null, ExceptionDispatchInfo.Capture(exception));

    public static WorkflowRunEnd Fail(AppError error) => new(WorkflowRunEndKind.Fail, default, error, null);

    public static WorkflowRunEnd Differs(AppError error, WorkflowMismatch mismatch) =>
        new(WorkflowRunEndKind.Differs, default, error, null) { Mismatch = mismatch };

    public static WorkflowRunEnd UndoFailed(AppError error) => new(WorkflowRunEndKind.UndoFailed, default, error, null);

    public static readonly WorkflowRunEnd Stop = new(WorkflowRunEndKind.Stop, default, null, null);

    public static readonly WorkflowRunEnd StopRequested = new(WorkflowRunEndKind.StopRequested, default, null, null);

    public static readonly WorkflowRunEnd Cancelled = new(WorkflowRunEndKind.Cancelled, default, null, null);
}
