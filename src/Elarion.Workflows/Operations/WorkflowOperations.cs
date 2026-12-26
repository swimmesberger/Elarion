using System.ComponentModel;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Elarion.Abstractions;
using Elarion.Abstractions.Auditing;
using Elarion.Abstractions.Paging;
using Elarion.Abstractions.Modules;
using Elarion.Abstractions.Pipeline;
using Elarion.Abstractions.Serialization;
using Elarion.Abstractions.Workflows;
using Elarion.Jobs;
using Elarion.Jobs.Operations;
using Elarion.Paging;
using Elarion.StoredErrorJson;

// Spec 0083, FR-042: the operations on workflow runs are a part of the Jobs module. Elarion.Jobs does not know workflows,
// so this package carries them; a host that references both has them, switched with the module, and the module's
// permission sets hold their permissions.
[assembly: ModulePart("Jobs")]

namespace Elarion.Workflows.Operations;

/// <summary>The error codes of the operations on workflow runs (spec 0083, FR-042 to FR-044).</summary>
public static class WorkflowOperationErrors {
    /// <summary>No run has the id, or, called in a tenant, the run is one of another tenant or of none.</summary>
    public const string NotFound = "workflows.not_found";

    /// <summary>A cursor that this list did not answer.</summary>
    public const string MalformedCursor = "workflows.malformed_cursor";

    /// <summary>A request that names neither a run nor a key, or both, or a key without its workflow.</summary>
    public const string InvalidRequest = "workflows.invalid_request";

    /// <summary>
    /// A call in no tenant or in the system scope on a host that keeps a store per tenant: the runs are in the tenants'
    /// stores, and the caller repeats the call in the tenant.
    /// </summary>
    public const string TenantRequired = "workflows.tenant_required";

    /// <summary>The run has no record of the name a retry from a step names.</summary>
    public const string StepNotFound = "workflows.step_not_found";

    /// <summary>The run succeeded, or was superseded: a retry from a step does not run it again.</summary>
    public const string NotRetryable = "workflows.not_retryable";

    /// <summary>The run is not stalled: it has no change to accept.</summary>
    public const string NotStalled = "workflows.not_stalled";

    /// <summary>An advance of the run runs on a worker now; the operator repeats the repair once it ended.</summary>
    public const string Advancing = "workflows.run_advancing";

    /// <summary>The run ended, and a newer run of its key was started: only the latest run of a key is reopened.</summary>
    public const string NewerRun = "workflows.newer_run";

    /// <summary>A record the repair would delete runs as a job that has not ended.</summary>
    public const string StepJobOpen = "workflows.step_job_open";

    /// <summary>The repair would keep the record of a step whose undo ran, and delete the undo's record.</summary>
    public const string StepUndone = "workflows.step_undone";

    /// <summary>The run's workflow declares no signal of the name.</summary>
    public const string SignalNotFound = "workflows.signal_not_found";

    /// <summary>The value does not read as the signal's type, or is too large.</summary>
    public const string SignalUnreadable = "workflows.signal_unreadable";

    // The operations' answers to a call that names a run the caller does not see, and to one in no tenant where the runs
    // are in the tenants' stores.
    internal static AppError RunNotFound(Guid runId) {
        return AppError.NotFound($"No workflow run has the id {runId}.", NotFound);
    }

    internal static AppError? OutsideTenant(IServiceProvider services) {
        return WorkflowRunStore.IsOutsideTenant(services)
            ? AppError.Forbidden(
                "The workflow runs are kept in the tenants' stores, and the call is in no tenant or in the system scope, "
                + "where the host keeps a store per tenant. Repeat it in the tenant of the run.", TenantRequired)
            : null;
    }
}

/// <summary>Which workflow runs a list takes. Every part is optional, and the parts narrow each other.</summary>
public sealed record WorkflowRunFilter {
    /// <summary>The runs of one workflow; a workflow's name finds its runs stored under its former names too.</summary>
    [Description("The runs of one workflow, such as orders.fulfil.")]
    public string? Workflow { get; init; }

    /// <summary>The runs in one state; <see cref="WorkflowRunState.Stalled"/> takes the stalled runs only.</summary>
    [Description("The runs in one state: Running, Stalled, Succeeded, Failed or Cancelled.")]
    public WorkflowRunState? State { get; init; }

    /// <summary>The runs of one key.</summary>
    [Description("The runs of one key, as it was started with.")]
    public string? Key { get; init; }
}

/// <summary>Lists the workflow runs that match a filter, newest first, a page at a time.</summary>
public sealed record ListRuns : IQuery, IKeysetPageRequest {
    /// <summary>Which runs; <see langword="null"/> for every run the caller sees.</summary>
    [Description("Which runs; leave it out for every run.")]
    public WorkflowRunFilter? Filter { get; init; }

    /// <inheritdoc />
    [Description("The endCursor of the page before, to read the page after it.")]
    public string? After { get; init; }

    /// <inheritdoc />
    [Description("The startCursor of the page after, to read the page before it.")]
    public string? Before { get; init; }

    /// <summary>How many runs a page holds: 20 unless set, at most <see cref="JobsModule.MaxPageSize"/>.</summary>
    [Description("How many runs a page holds: 20 unless set, at most 100.")]
    public int Size { get; init; } = 20;
}

/// <summary>A page of runs as <c>workflows.runs.list</c> answers it, newest first.</summary>
public sealed record WorkflowRunPage {
    /// <summary>The runs of the page, newest first, without their inputs and steps.</summary>
    public required IReadOnlyList<WorkflowRunSummary> Items { get; init; }

    /// <summary>The cursor of the page's first run: send it as <see cref="ListRuns.Before"/> for the page before.</summary>
    public string? StartCursor { get; init; }

    /// <summary>The cursor of the page's last run: send it as <see cref="ListRuns.After"/> for the page after.</summary>
    public string? EndCursor { get; init; }

    /// <summary>Whether older runs follow this page.</summary>
    public bool HasNext { get; init; }

    /// <summary>Whether newer runs precede this page.</summary>
    public bool HasPrevious { get; init; }
}

/// <summary>What a run waits for: a signal, a time, or the job a step runs as.</summary>
[System.Text.Json.Serialization.JsonConverter(typeof(System.Text.Json.Serialization.JsonStringEnumConverter<WorkflowWaitKind>))]
public enum WorkflowWaitKind {
    /// <summary>A signal (<c>run.WaitForSignalAsync</c>), until its timeout if it has one.</summary>
    Signal,

    /// <summary>A time (<c>run.DelayAsync</c>).</summary>
    Delay,

    /// <summary>The job a step runs as (<c>run.StepAsJobAsync</c>), or an undo that runs as a job.</summary>
    Job
}

/// <summary>What an open run waits for, read from its waiting record.</summary>
public sealed record WorkflowRunWait {
    /// <summary>Whether it waits for a signal, a time or a step's job.</summary>
    public required WorkflowWaitKind Kind { get; init; }

    /// <summary>The waiting record's name: <c>@signal:approval#1</c>, <c>@delay#1</c>, or the step's name.</summary>
    public required string Record { get; init; }

    /// <summary>The signal's name, for a wait for a signal.</summary>
    public string? Signal { get; init; }

    /// <summary>The id of the job the step runs as, for a step's job: <c>jobs.get</c> reads it.</summary>
    public Guid? JobId { get; init; }

    /// <summary>
    /// Until when: the time a delay ends, or a wait for a signal times out; <see langword="null"/> for a wait without a
    /// timeout and for a step's job.
    /// </summary>
    public DateTimeOffset? Until { get; init; }
}

/// <summary>A run as <c>workflows.runs.list</c> shows it: never its input, a step's request, answer or error.</summary>
public sealed record WorkflowRunSummary {
    /// <summary>The run's id.</summary>
    public required Guid Id { get; init; }

    /// <summary>The workflow's name the run was stored under.</summary>
    public required string Workflow { get; init; }

    /// <summary>The run's key.</summary>
    public required string Key { get; init; }

    /// <summary>Where the run stands; <see cref="WorkflowRunState.Stalled"/> for an open run whose steps no longer fit the code.</summary>
    public required WorkflowRunState State { get; init; }

    /// <summary>The advances a worker started.</summary>
    public required int Advances { get; init; }

    /// <summary>When the run was started.</summary>
    public required DateTimeOffset StartedAt { get; init; }

    /// <summary>When the run ended.</summary>
    public DateTimeOffset? EndedAt { get; init; }

    /// <summary>Since when the run is stalled.</summary>
    public DateTimeOffset? StalledAt { get; init; }

    /// <summary>Whether a cancel with undo ended the run before every undo ran (FR-028).</summary>
    public bool UndoIncomplete { get; init; }

    /// <summary>What an open run waits for; <see langword="null"/> for a run that is due, advancing or ended.</summary>
    public WorkflowRunWait? WaitsFor { get; init; }
}

/// <summary>Reads one workflow run with its steps.</summary>
public sealed record GetRun : IQuery {
    /// <summary>The run's id.</summary>
    [Description("The run's id.")]
    public required Guid Id { get; init; }
}

/// <summary>What a record of a run is: a step, a wait for a signal, a delay, or an undo.</summary>
[System.Text.Json.Serialization.JsonConverter(typeof(System.Text.Json.Serialization.JsonStringEnumConverter<WorkflowRecordKind>))]
public enum WorkflowRecordKind {
    /// <summary>A step: a handler's answer, in the advance or as a job.</summary>
    Step,

    /// <summary>A wait for a signal (<c>@signal:approval#1</c>).</summary>
    Signal,

    /// <summary>A delay (<c>@delay#1</c>).</summary>
    Delay,

    /// <summary>The undo of a step (<c>@undo:deploy</c>).</summary>
    Undo
}

/// <summary>A record of a run as <c>workflows.runs.get</c> shows it.</summary>
public sealed record WorkflowRunStep {
    /// <summary>The record's name: the step's, or <c>@signal:approval#1</c>, <c>@delay#1</c>, <c>@undo:deploy</c>.</summary>
    public required string Name { get; init; }

    /// <summary>The record's place in the run, from 1: the order the steps ran in.</summary>
    public required int Position { get; init; }

    /// <summary>What the record is.</summary>
    public required WorkflowRecordKind Kind { get; init; }

    /// <summary>Where the step stands.</summary>
    public required WorkflowStepState State { get; init; }

    /// <summary>The step's id: the idempotency key its handler sees, and the id of the job it runs as.</summary>
    public required Guid StepId { get; init; }

    /// <summary>When the record was written: when the step ended, or began to wait.</summary>
    public required DateTimeOffset RecordedAt { get; init; }

    /// <summary>Until when a delay or a wait for a signal waits; <see langword="null"/> for another record.</summary>
    public DateTimeOffset? Until { get; init; }

    /// <summary>
    /// The answer as the run recorded it, the JSON its replay hands back; the value of a signal that arrived. It can hold
    /// personal data, so only this operation answers it, as only <c>jobs.get</c> answers a job's command.
    /// </summary>
    public JsonElement? Answer { get; init; }

    /// <summary>The error of a step that failed.</summary>
    public AppError? Error { get; init; }
}

/// <summary>One run as <c>workflows.runs.get</c> answers it, from the stored rows: no workflow code runs.</summary>
public sealed record WorkflowRunDetails {
    /// <summary>The run, as the list shows it.</summary>
    public required WorkflowRunSummary Run { get; init; }

    /// <summary>
    /// When the run's next advance is due: the end of a delay, the timeout of a wait, or now; <see langword="null"/> for a
    /// run that waits without a time, is stalled or ended.
    /// </summary>
    public DateTimeOffset? DueAt { get; init; }

    /// <summary>
    /// The run's input as it was started with. It can hold personal data, so only this operation answers it, as
    /// <c>jobs.get</c> answers a job's command.
    /// </summary>
    public required JsonElement Input { get; init; }

    /// <summary>The run's last error: its method's failure, or what ended it.</summary>
    public AppError? Error { get; init; }

    /// <summary>The sentence a stalled run's advance wrote: the step it found and the one the code asked for.</summary>
    public string? StallReason { get; init; }

    /// <summary>Whether a cancel was asked, and the run has not ended yet: it ends at its next advance.</summary>
    public bool CancelRequested { get; init; }

    /// <summary>Whether the run runs its undos: a cancel with undo, or a failure after which the method undoes its steps.</summary>
    public bool Undoing { get; init; }

    /// <summary>The run's records, in the order they were written.</summary>
    public required IReadOnlyList<WorkflowRunStep> Steps { get; init; }
}

/// <summary>Cancels a workflow run.</summary>
public sealed record CancelRun : ICommand {
    /// <summary>The run's id.</summary>
    [Description("The run's id.")]
    public required Guid Id { get; init; }

    /// <summary>Whether the run first runs the undos of its recorded steps, in reverse order.</summary>
    [Description("Whether the run first runs the undos of its recorded steps, newest first.")]
    public required bool Undo { get; init; }
}

/// <summary>What <c>workflows.runs.cancel</c> did.</summary>
public sealed record CancelledRun {
    /// <summary>What <see cref="IWorkflows.CancelAsync(Guid, bool, CancellationToken)"/> answered.</summary>
    public required WorkflowCancelOutcome Outcome { get; init; }
}

/// <summary>Runs a workflow run again from one of its steps.</summary>
public sealed record RetryRunFrom : ICommand {
    /// <summary>The run's id.</summary>
    [Description("The run's id.")]
    public required Guid Id { get; init; }

    /// <summary>The record to run again from, by its name, as <c>workflows.runs.get</c> shows it.</summary>
    [Description("The name of the step to run again from, as workflows.runs.get shows it.")]
    public required string Step { get; init; }
}

/// <summary>What a repair of a run did: the records it deleted. The run goes on from the first.</summary>
public sealed record RepairedRun {
    /// <summary>The record the run goes on from.</summary>
    public required string From { get; init; }

    /// <summary>The names of the records it deleted, in their order: these run again.</summary>
    public required IReadOnlyList<string> Deleted { get; init; }

    /// <summary>Whether the run had ended, and waits again.</summary>
    public required bool Reopened { get; init; }
}

/// <summary>Lets a stalled workflow run go on with the code from its first step that does not fit.</summary>
public sealed record AcceptRunChange : ICommand {
    /// <summary>The run's id.</summary>
    [Description("The run's id.")]
    public required Guid Id { get; init; }
}

/// <summary>Sends a signal to a workflow run, by its id or by its workflow and key.</summary>
public sealed record SignalRun : ICommand {
    /// <summary>The run's id; or leave it out and name <see cref="Workflow"/> and <see cref="Key"/>.</summary>
    [Description("The run's id; or leave it out and name the workflow and the key.")]
    public Guid? Id { get; init; }

    /// <summary>The workflow, with <see cref="Key"/>: the signal goes to the latest run of the key.</summary>
    [Description("The workflow, with the key: the signal goes to the latest run of the key.")]
    public string? Workflow { get; init; }

    /// <summary>The run's key, with <see cref="Workflow"/>.</summary>
    [Description("The run's key, with the workflow.")]
    public string? Key { get; init; }

    /// <summary>The signal's name, as the workflow declares it.</summary>
    [Description("The signal's name, as the workflow declares it, such as approval.")]
    public required string Signal { get; init; }

    /// <summary>The signal's value as JSON: it must read as the signal's type.</summary>
    [Description("The signal's value as JSON; it must read as the type the workflow declares for the signal.")]
    public required JsonElement Value { get; init; }
}

/// <summary>What <c>workflows.runs.signal</c> did.</summary>
public sealed record SignalledRun {
    /// <summary>What the send answered: the signal is kept, or no run took it.</summary>
    public required WorkflowSignalOutcome Outcome { get; init; }
}

/// <summary>
/// Lists the workflow runs that match a filter, newest first (by their ids, which are minted when they are started), a page
/// at a time: each run with its workflow, key, state (a stalled run as stalled), advances, times and what it waits for,
/// never its input or a step's request, answer or error.
/// </summary>
[Operation(JobsModule.ListRuns, Transports = WorkflowRunViews.Transports)]
[Description("Lists the workflow runs that match a filter (workflow, state including stalled, key), newest first, a page at a time, with what each waits for.")]
[ProducesError(WorkflowOperationErrors.MalformedCursor, ErrorKind.Validation)]
[ProducesError(WorkflowOperationErrors.TenantRequired, ErrorKind.Forbidden)]
internal sealed class ListRunsHandler(WorkflowRunBrowser runs, IServiceProvider services)
    : IHandler<ListRuns, Result<WorkflowRunPage>> {
    /// <inheritdoc />
    public async ValueTask<Result<WorkflowRunPage>> HandleAsync(ListRuns query, CancellationToken ct) {
        if (WorkflowOperationErrors.OutsideTenant(services) is { } outside) return outside;

        try {
            var (page, waiting) = await runs.ListAsync(query.Filter, query, JobsModule.MaxPageSize, ct)
                .ConfigureAwait(false);
            var items = new WorkflowRunSummary[page.Items.Count];
            for (var i = 0; i < items.Length; i++)
                items[i] = WorkflowRunViews.Summary(page.Items[i], waiting.GetValueOrDefault(page.Items[i].Id));

            return new WorkflowRunPage {
                Items = items, StartCursor = page.StartCursor, EndCursor = page.EndCursor, HasNext = page.HasNext,
                HasPrevious = page.HasPrevious
            };
        }
        catch (MalformedCursorException) {
            return AppError.Validation("The cursor is not one this list answered.", WorkflowOperationErrors.MalformedCursor);
        }
    }
}

/// <summary>
/// Reads one workflow run from its stored rows: what the list shows, its input, its last error, its stall's sentence, its
/// cancel and undo state, and its records in order with their states, times, waits and answers. No workflow code runs, so
/// a run whose workflow no longer builds is read as well.
/// </summary>
[Operation(JobsModule.GetRun, Transports = WorkflowRunViews.Transports)]
[Description("Reads one workflow run by its id from the stored rows: its state, input, what it waits for and until when, its stall, and its steps in order with their states, times, answers and errors.")]
[ProducesError(WorkflowOperationErrors.NotFound, ErrorKind.NotFound)]
[ProducesError(WorkflowOperationErrors.TenantRequired, ErrorKind.Forbidden)]
internal sealed class GetRunHandler(WorkflowRunBrowser runs, IServiceProvider services)
    : IHandler<GetRun, Result<WorkflowRunDetails>> {
    /// <inheritdoc />
    public async ValueTask<Result<WorkflowRunDetails>> HandleAsync(GetRun query, CancellationToken ct) {
        if (WorkflowOperationErrors.OutsideTenant(services) is { } outside) return outside;
        if (await runs.FindAsync(query.Id, ct).ConfigureAwait(false) is not { } found)
            return WorkflowOperationErrors.RunNotFound(query.Id);

        var (run, input, records, dueAt) = found;
        var waiting = WorkflowRunStates.IsOpen(run.State)
            ? records.LastOrDefault(static r => r.State == WorkflowStepStates.Waiting)
            : null;
        var steps = new WorkflowRunStep[records.Count];
        for (var i = 0; i < steps.Length; i++) steps[i] = WorkflowRunViews.Step(records[i]);

        using var document = JsonDocument.Parse(input);
        var open = WorkflowRunStates.IsOpen(run.State);
        return new WorkflowRunDetails {
            Run = WorkflowRunViews.Summary(run, waiting),
            DueAt = dueAt,
            Input = document.RootElement.Clone(),
            Error = StoredError.Read(run.Error),
            StallReason = run.IsStalled ? run.StallReason : null,
            CancelRequested = open && run.CancelMode is not null,
            Undoing = open && run.Undoing,
            Steps = steps
        };
    }
}

/// <summary>
/// Cancels a workflow run, with or without the undos of its recorded steps: what
/// <see cref="IWorkflows.CancelAsync(Guid, bool, CancellationToken)"/> does, and its outcome.
/// </summary>
[Operation(JobsModule.CancelRun, Transports = WorkflowRunViews.Transports)]
[Auditable(RequiresTrail = false)]
[Description("Cancels one workflow run, with or without the undos of its recorded steps, and answers the outcome.")]
[ProducesError(WorkflowOperationErrors.TenantRequired, ErrorKind.Forbidden)]
internal sealed class CancelRunHandler(IWorkflows workflows, IAuditScope audit, IServiceProvider services)
    : IHandler<CancelRun, Result<CancelledRun>> {
    /// <inheritdoc />
    public async ValueTask<Result<CancelledRun>> HandleAsync(CancelRun command, CancellationToken ct) {
        audit.SetResourceId(command.Id.ToString());
        audit.AddDetail("undo", command.Undo ? "true" : "false");
        if (WorkflowOperationErrors.OutsideTenant(services) is { } outside) return outside;

        var outcome = await workflows.CancelAsync(command.Id, command.Undo, ct).ConfigureAwait(false);
        audit.AddDetail("outcome", outcome.ToString());
        return new CancelledRun { Outcome = outcome };
    }
}

/// <summary>
/// Runs a workflow run again from one of its records: deletes that record and every later one, the waits, delays and
/// undos among them, and lets the run go on from there, reopening a failed or cancelled run. The earlier steps are not
/// run again: their answers stay recorded.
/// </summary>
[Operation(JobsModule.RetryRunFrom, Transports = WorkflowRunViews.Transports)]
[Auditable(RequiresTrail = false)]
[Description("Runs one workflow run again from a named step: deletes that step's record and every later one, and lets the run go on from there; a failed or cancelled run waits again.")]
[ProducesError(WorkflowOperationErrors.NotFound, ErrorKind.NotFound)]
[ProducesError(WorkflowOperationErrors.StepNotFound, ErrorKind.NotFound)]
[ProducesError(WorkflowOperationErrors.NotRetryable, ErrorKind.Conflict)]
[ProducesError(WorkflowOperationErrors.Advancing, ErrorKind.Conflict)]
[ProducesError(WorkflowOperationErrors.NewerRun, ErrorKind.Conflict)]
[ProducesError(WorkflowOperationErrors.StepJobOpen, ErrorKind.Conflict)]
[ProducesError(WorkflowOperationErrors.StepUndone, ErrorKind.Conflict)]
[ProducesError(WorkflowOperationErrors.TenantRequired, ErrorKind.Forbidden)]
internal sealed class RetryRunFromHandler(WorkflowRunRepairs repairs, IAuditScope audit, IServiceProvider services)
    : IHandler<RetryRunFrom, Result<RepairedRun>> {
    /// <inheritdoc />
    public async ValueTask<Result<RepairedRun>> HandleAsync(RetryRunFrom command, CancellationToken ct) {
        audit.SetResourceId(command.Id.ToString());
        audit.AddDetail("step", command.Step);
        if (WorkflowOperationErrors.OutsideTenant(services) is { } outside) return outside;

        var repaired = await repairs.RetryFromAsync(command.Id, command.Step, ct).ConfigureAwait(false);
        return WorkflowRunViews.Repaired(repaired, audit);
    }
}

/// <summary>
/// Lets a stalled workflow run go on with the code: deletes its records from the first one that no longer fits, where its
/// advance stopped, and makes it due. The steps before it are not run again.
/// </summary>
[Operation(JobsModule.AcceptRunChange, Transports = WorkflowRunViews.Transports)]
[Auditable(RequiresTrail = false)]
[Description("Lets one stalled workflow run go on with the current code from its first step that no longer fits: deletes the records from there on and makes the run due.")]
[ProducesError(WorkflowOperationErrors.NotFound, ErrorKind.NotFound)]
[ProducesError(WorkflowOperationErrors.NotStalled, ErrorKind.Conflict)]
[ProducesError(WorkflowOperationErrors.Advancing, ErrorKind.Conflict)]
[ProducesError(WorkflowOperationErrors.StepJobOpen, ErrorKind.Conflict)]
[ProducesError(WorkflowOperationErrors.StepUndone, ErrorKind.Conflict)]
[ProducesError(WorkflowOperationErrors.TenantRequired, ErrorKind.Forbidden)]
internal sealed class AcceptRunChangeHandler(WorkflowRunRepairs repairs, IAuditScope audit, IServiceProvider services)
    : IHandler<AcceptRunChange, Result<RepairedRun>> {
    /// <inheritdoc />
    public async ValueTask<Result<RepairedRun>> HandleAsync(AcceptRunChange command, CancellationToken ct) {
        audit.SetResourceId(command.Id.ToString());
        if (WorkflowOperationErrors.OutsideTenant(services) is { } outside) return outside;

        var repaired = await repairs.AcceptChangeAsync(command.Id, ct).ConfigureAwait(false);
        return WorkflowRunViews.Repaired(repaired, audit);
    }
}

/// <summary>
/// Sends a signal to a workflow run, by its id or by its workflow and key: the run's workflow names the signal, and the
/// value is read as the signal's type with the host's JSON metadata, then kept as a send from code keeps it.
/// </summary>
[Operation(JobsModule.SignalRun, Transports = WorkflowRunViews.Transports)]
[Auditable(RequiresTrail = false)]
[Description("Sends a signal its workflow declares to one workflow run, by the run's id or by its workflow and key, with a JSON value of the signal's type, and answers the outcome.")]
[ProducesError(WorkflowOperationErrors.NotFound, ErrorKind.NotFound)]
[ProducesError(WorkflowOperationErrors.InvalidRequest, ErrorKind.Validation)]
[ProducesError(WorkflowOperationErrors.SignalNotFound, ErrorKind.NotFound)]
[ProducesError(WorkflowOperationErrors.SignalUnreadable, ErrorKind.Validation)]
[ProducesError(WorkflowOperationErrors.TenantRequired, ErrorKind.Forbidden)]
internal sealed class SignalRunHandler(
    SqlWorkflows workflows,
    WorkflowRunBrowser runs,
    WorkflowCatalog catalog,
    IElarionJsonSerialization json,
    IAuditScope audit,
    IServiceProvider services) : IHandler<SignalRun, Result<SignalledRun>> {
    /// <inheritdoc />
    public async ValueTask<Result<SignalledRun>> HandleAsync(SignalRun command, CancellationToken ct) {
        if (command.Id is { } id) audit.SetResourceId(id.ToString());
        if (command.Workflow is not null) audit.AddDetail("workflow", command.Workflow);
        if (command.Key is not null) audit.AddDetail("key", command.Key);
        audit.AddDetail("signal", command.Signal);
        if (WorkflowOperationErrors.OutsideTenant(services) is { } outside) return outside;

        if (command.Id is null == (command.Workflow is null && command.Key is null)
            || (command.Id is null && (command.Workflow is null || command.Key is null)))
            return AppError.Validation("Name the run by its id, or by its workflow and its key; not both.",
                WorkflowOperationErrors.InvalidRequest);

        // The run's workflow, which declares the signal; for a key, the workflow named, which finds its runs under its
        // former names too.
        WorkflowDescriptor workflow;
        if (command.Id is { } runId) {
            if (await runs.WorkflowOfAsync(runId, ct).ConfigureAwait(false) is not { } stored)
                return WorkflowOperationErrors.RunNotFound(runId);
            if (!catalog.TryGetByName(stored, out workflow))
                return AppError.NotFound(
                    $"The run {runId} is a run of the workflow '{stored}', which this application no longer "
                    + "composes: no signal of it is known.", WorkflowOperationErrors.SignalNotFound);
        } else if (!catalog.TryGetByName(command.Workflow!, out workflow)) {
            return AppError.NotFound($"No workflow is named '{command.Workflow}'.", WorkflowOperationErrors.NotFound);
        }

        if (workflow.Signals.FirstOrDefault(s => string.Equals(s.Name, command.Signal, StringComparison.Ordinal)) is not
            { } signal)
            return AppError.NotFound(
                $"The workflow '{workflow.Name}' declares no signal named '{command.Signal}'. It declares "
                + (workflow.Signals.Count == 0
                    ? "none."
                    : string.Join(", ", workflow.Signals.Select(static s => $"'{s.Name}'")) + "."),
                WorkflowOperationErrors.SignalNotFound);

        if (Read(signal, command.Value) is not { } value)
            return AppError.Validation(
                $"The value does not read as the value of the signal '{signal.Name}' of the workflow '{workflow.Name}', or "
                + $"is over the {IWorkflowRun.MaxAnswerBytes.ToString("N0", CultureInfo.InvariantCulture)} bytes (1 MB) a "
                + "recorded value has.", WorkflowOperationErrors.SignalUnreadable);

        var outcome = command.Id is { } to
            ? await workflows.SignalStoredAsync(workflow, signal, value, to, ct).ConfigureAwait(false)
            : await workflows.SignalStoredAsync(workflow, signal, value, command.Key!, ct).ConfigureAwait(false);
        audit.AddDetail("outcome", outcome.ToString());
        return new SignalledRun { Outcome = outcome };
    }

    // The value read as the signal's type with the composed host's metadata, and written again as the store keeps a value
    // sent from code; null when it does not read, reads as null, or is too large.
    private string? Read(Signal signal, JsonElement value) {
        var type = json.GetTypeInfo(signal.ValueType);
        object? read;
        try {
            read = value.Deserialize(type);
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException or InvalidOperationException
                                       or FormatException or ArgumentException) {
            return null;
        }

        if (read is null) return null;

        var bytes = JsonSerializer.SerializeToUtf8Bytes(read, type);
        return bytes.Length > IWorkflowRun.MaxAnswerBytes ? null : Encoding.UTF8.GetString(bytes);
    }
}

// What the operations show of a run's rows.
internal static class WorkflowRunViews {
    // Where the operations on runs are reached: as the other operations of the Jobs module are.
    public const OperationTransports Transports = OperationTransports.Rpc | OperationTransports.Connection | OperationTransports.Mcp;

    public static WorkflowRunSummary Summary(WorkflowRunListRow run, WorkflowStepRow? waiting) {
        var open = WorkflowRunStates.IsOpen(run.State);
        return new WorkflowRunSummary {
            Id = run.Id,
            Workflow = run.Workflow,
            Key = run.RunKey,
            State = run.IsStalled ? WorkflowRunState.Stalled : WorkflowRunStates.Of(run.State),
            Advances = run.Advances,
            StartedAt = run.StartedOnUtc,
            EndedAt = run.EndedOnUtc,
            StalledAt = run.IsStalled ? run.StalledOnUtc : null,
            UndoIncomplete = run.UndoIncomplete,
            WaitsFor = open && waiting is not null ? Wait(waiting) : null
        };
    }

    public static WorkflowRunStep Step(WorkflowStepRow record) {
        JsonElement? answer = null;
        if (record.Answer is { } text) {
            using var document = JsonDocument.Parse(text);
            answer = document.RootElement.Clone();
        }

        return new WorkflowRunStep {
            Name = record.Name,
            Position = record.Position,
            Kind = KindOf(record.Name),
            State = WorkflowStepStates.Of(record.State),
            StepId = record.StepId,
            RecordedAt = record.EndedOnUtc,
            Until = record.UntilOnUtc,
            Answer = answer,
            Error = StoredError.Read(record.Error)
        };
    }

    public static Result<RepairedRun> Repaired(Result<WorkflowRunRepair> repaired, IAuditScope audit) {
        if (!repaired.IsSuccess) return repaired.Error;

        var repair = repaired.Value;
        audit.AddDetail("from", repair.From);
        audit.AddDetail("deleted", repair.Deleted.Count.ToString(CultureInfo.InvariantCulture));
        audit.AddDetail("reopened", repair.Reopened ? "true" : "false");
        return new RepairedRun { From = repair.From, Deleted = repair.Deleted, Reopened = repair.Reopened };
    }

    private static WorkflowRecordKind KindOf(string name) {
        if (name.StartsWith(WorkflowRun.UndoMark, StringComparison.Ordinal)) return WorkflowRecordKind.Undo;
        if (name.StartsWith(WorkflowRun.SignalMark, StringComparison.Ordinal)) return WorkflowRecordKind.Signal;
        return name.StartsWith(WorkflowRun.DelayMark, StringComparison.Ordinal)
            ? WorkflowRecordKind.Delay
            : WorkflowRecordKind.Step;
    }

    private static WorkflowRunWait Wait(WorkflowStepRow record) {
        return KindOf(record.Name) switch {
            WorkflowRecordKind.Signal => new WorkflowRunWait {
                Kind = WorkflowWaitKind.Signal,
                Record = record.Name,
                Signal = WorkflowRun.SignalOf(record.Name),
                Until = record.UntilOnUtc
            },
            WorkflowRecordKind.Delay => new WorkflowRunWait {
                Kind = WorkflowWaitKind.Delay, Record = record.Name, Until = record.UntilOnUtc
            },
            _ => new WorkflowRunWait { Kind = WorkflowWaitKind.Job, Record = record.Name, JobId = record.StepId }
        };
    }
}
