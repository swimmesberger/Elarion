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
/// <b>The test host's check (FR-041).</b> On a test's drain the method is called a second time after the advance, against
/// the run's whole record, answered from the stored JSON alone: it must ask for exactly the recorded steps, in their order.
/// A difference fails the run with <see cref="WorkflowErrors.ReplayDiffers"/>, which the drain throws.
/// </para>
/// </remarks>
internal sealed class WorkflowAdvance(
    IServiceProvider services,
    ISqlSession session,
    JobRun job,
    IElarionJsonSerialization json,
    ILogger<WorkflowAdvance>? logger = null) {
    private readonly ILogger _logger = logger ?? (ILogger)NullLogger.Instance;

    /// <summary>Advances the run of the scope's job, and answers the error the job ends or waits with, or none.</summary>
    public async ValueTask<AppError?> RunAsync(WorkflowDescriptor workflow, object input, CancellationToken ct) {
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

        var records = await session.QueryAsync<WorkflowStepRow>(
                $"SELECT {WorkflowStepRow.Columns} FROM elarion_workflow_steps WHERE run_id = {runId} ORDER BY position",
                ct)
            .ConfigureAwait(false);
        var context = new WorkflowRunContext(services, session, job, json, _logger, workflow, run, records, ct);

        var end = await DriveAsync(workflow, input, new WorkflowRun(context, WorkflowRunMode.Live)).ConfigureAwait(false);
        if (job.IsTestDrain && end.Kind is WorkflowRunEndKind.Completed or WorkflowRunEndKind.Retry or WorkflowRunEndKind.Thrown
                or WorkflowRunEndKind.Wait) {
            var check = new WorkflowRun(context, WorkflowRunMode.Check);
            var checkEnd = await DriveAsync(workflow, input, check).ConfigureAwait(false);
            if (checkEnd.Kind == WorkflowRunEndKind.Completed && check.Asked < context.Records.Count)
                checkEnd = WorkflowRunEnd.Differs(WorkflowRunErrors.ReplayDiffers(context, check.Asked + 1,
                    asked: null, recorded: context.Records[check.Asked].Name));
            if (checkEnd.Kind == WorkflowRunEndKind.Differs) end = checkEnd;
        }

        switch (end.Kind) {
            case WorkflowRunEndKind.Completed:
                if (end.Result.IsSuccess) return null;
                // The method's decision: not tried again (FR-024).
                job.FailsForGood = true;
                return end.Result.Error;
            case WorkflowRunEndKind.Thrown:
                end.Exception!.Throw();
                return null;
            case WorkflowRunEndKind.Retry:
                return end.Error;
            case WorkflowRunEndKind.Wait:
                // FR-022: the run's job waits, holding nothing, until its step's job ends, a signal arrives or its time comes.
                job.WaitFor(end.WaitsFor!);
                return null;
            case WorkflowRunEndKind.Differs:
                // A run that no longer fits its code is tried again until a later version stalls it (FR-030); a test
                // fails at once (FR-041).
                if (!job.IsTestDrain) {
                    _logger.LogWarning("The workflow run {RunId} ({Workflow}) does not fit its record: {Reason}", runId,
                        workflow.Name, end.Error!.Message);
                    return end.Error;
                }

                job.FailsForGood = true;
                return end.Error;
            default:
                job.FailsForGood = true;
                return end.Error;
        }
    }

    // Calls the method until it returns or a step suspends the run. A suspended method awaits a task that never
    // completes and that nothing references: its state machine is left to the garbage collector.
    private static async Task<WorkflowRunEnd> DriveAsync(WorkflowDescriptor workflow, object input, WorkflowRun run) {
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
    }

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

    public void Add(WorkflowStepRow record) {
        Records.Add(record);
        _byName[record.Name] = record;
    }

    /// <summary>Puts the answered record of a step that waited for its job in the place of its waiting record (FR-012).</summary>
    public void Replace(WorkflowStepRow record) {
        var index = Records.FindIndex(r => r.Name == record.Name);
        Records[index] = record;
        _byName[record.Name] = record;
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

    /// <summary>The method asked for steps that differ from the record.</summary>
    Differs,

    /// <summary>The test host's check reached the end of the record.</summary>
    Stop,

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

    public static WorkflowRunEnd Completed(Result result) => new(WorkflowRunEndKind.Completed, result, null, null);

    public static WorkflowRunEnd Wait(JobWait wait) => new(WorkflowRunEndKind.Wait, default, null, null) { WaitsFor = wait };

    public static WorkflowRunEnd Retry(AppError error) => new(WorkflowRunEndKind.Retry, default, error, null);

    public static WorkflowRunEnd Thrown(Exception exception) =>
        new(WorkflowRunEndKind.Thrown, default, null, ExceptionDispatchInfo.Capture(exception));

    public static WorkflowRunEnd Fail(AppError error) => new(WorkflowRunEndKind.Fail, default, error, null);

    public static WorkflowRunEnd Differs(AppError error) => new(WorkflowRunEndKind.Differs, default, error, null);

    public static readonly WorkflowRunEnd Stop = new(WorkflowRunEndKind.Stop, default, null, null);
}
