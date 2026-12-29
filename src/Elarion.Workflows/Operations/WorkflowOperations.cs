using System.ComponentModel;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Elarion.Abstractions;
using Elarion.Abstractions.Auditing;
using Elarion.Abstractions.Jobs;
using Elarion.Abstractions.Paging;
using Elarion.Abstractions.Pipeline;
using Elarion.Abstractions.Previews;
using Elarion.Abstractions.Serialization;
using Elarion.Abstractions.Workflows;
using Elarion.AmbientTenant;
using Elarion.Paging;
using Elarion.StoredErrorJson;

namespace Elarion.Workflows.Operations;

/// <summary>The error codes of the operations on workflow runs (spec 0083, FR-042 to FR-044).</summary>
public static class WorkflowOperationErrors {
    /// <summary>No run has the id, or, called in a tenant, the run is one of another tenant or of none.</summary>
    public const string NotFound = "workflows.not_found";

    /// <summary>A cursor that this list did not answer.</summary>
    public const string MalformedCursor = "workflows.malformed_cursor";

    /// <summary>
    /// A request that names neither a run nor a key, or both, or a key without its workflow; or a filter by trace that is no
    /// trace id or names no time of at most <see cref="WorkflowsModule.MaxTraceDays"/> days.
    /// </summary>
    public const string InvalidRequest = "workflows.invalid_request";

    /// <summary>
    /// The host has tenants, the call is in none, and the caller does not hold <see cref="WorkflowsModule.AllTenants"/>, with
    /// which a person reaches the runs of every tenant. On a host that keeps a store per tenant also with it, and in the system
    /// scope: the runs are in the tenants' stores. The caller repeats the call in the tenant.
    /// </summary>
    public const string TenantRequired = "workflows.tenant_required";

    /// <summary>The run has no record of the name a retry from a step names.</summary>
    public const string StepNotFound = "workflows.step_not_found";

    /// <summary>The run succeeded: a retry does not run it again.</summary>
    public const string NotRetryable = "workflows.not_retryable";

    /// <summary>The run has not ended and nothing in it failed: it waits, is about to go on, or is stalled.</summary>
    public const string NothingFailed = "workflows.nothing_failed";

    /// <summary>A change of many runs whose filter names no part.</summary>
    public const string EmptyFilter = "workflows.empty_filter";

    /// <summary>The run is not stalled: it has no change to accept.</summary>
    public const string NotStalled = "workflows.not_stalled";

    /// <summary>The run is stalled at no step of its record, since its input cannot be read: there is no change to accept.</summary>
    public const string NothingToAccept = "workflows.nothing_to_accept";

    /// <summary>An advance of the run runs on a worker now; the operator repeats the repair once it ended.</summary>
    public const string Advancing = "workflows.run_advancing";

    /// <summary>The run ended, and a newer run of its key was started: only the latest run of a key is reopened.</summary>
    public const string NewerRun = "workflows.newer_run";

    /// <summary>A record the repair would delete runs as a job that has not ended.</summary>
    public const string StepJobOpen = "workflows.step_job_open";

    /// <summary>The repair would go on from the record of a step whose undo ran. The message names the step to run again from.</summary>
    public const string StepUndone = "workflows.step_undone";

    /// <summary>The run's workflow declares no signal of the name.</summary>
    public const string SignalNotFound = "workflows.signal_not_found";

    /// <summary>The value does not read as the signal's type, or is too large.</summary>
    public const string SignalUnreadable = "workflows.signal_unreadable";

    // The operations' answers to a call that names a run the caller does not see, and to one in no tenant: where the runs are
    // in the tenants' stores nobody has any there, and elsewhere it takes the permission for all tenants (spec 0165, FR-029).
    internal static AppError RunNotFound(Guid runId) {
        return AppError.NotFound($"No workflow run has the id {runId}.", NotFound);
    }

    internal static AppError? OutsideTenant(IServiceProvider services) {
        return WorkflowRunStore.IsOutsideTenant(services)
            ? AppError.Forbidden(
                "The workflow runs are kept in the tenants' stores, and the call is in no tenant or in the system scope, "
                + "where the host keeps a store per tenant. Repeat it in the tenant of the run.", TenantRequired)
            : NoTenantCaller.Refuse(services, WorkflowsModule.AllTenants, "see or change the workflow runs of all tenants", TenantRequired);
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

    /// <summary>
    /// Whether only the runs in trouble are taken: open ones whose last advance failed and is tried again. Their state is
    /// <see cref="WorkflowRunState.Running"/>.
    /// </summary>
    [Description("Only the open runs whose last advance failed and is tried again.")]
    public bool InTrouble { get; init; } = false;

    /// <summary>The runs started from this time on.</summary>
    [Description("The runs started from this time on.")]
    public DateTimeOffset? StartedFrom { get; init; }

    /// <summary>The runs started before this time.</summary>
    [Description("The runs started before this time.")]
    public DateTimeOffset? StartedBefore { get; init; }

    /// <summary>The runs that ended from this time on.</summary>
    [Description("The runs that ended from this time on.")]
    public DateTimeOffset? EndedFrom { get; init; }

    /// <summary>The runs that ended before this time.</summary>
    [Description("The runs that ended before this time.")]
    public DateTimeOffset? EndedBefore { get; init; }

    /// <summary>
    /// The runs started in one trace, by its 32 hexadecimal digits: the reference an error message shows. Name
    /// <see cref="StartedFrom"/> and <see cref="StartedBefore"/> with it, at most <see cref="WorkflowsModule.MaxTraceDays"/>
    /// days apart.
    /// </summary>
    [Description("The runs started in one trace, by its id of 32 hexadecimal digits; needs startedFrom and startedBefore, at most 31 days apart.")]
    public string? TraceId { get; init; }

    /// <summary>Whether no part is set: a filter that takes every run.</summary>
    internal bool IsEmpty => Workflow is null && State is null && Key is null && !InTrouble && StartedFrom is null
                             && StartedBefore is null && EndedFrom is null && EndedBefore is null && TraceId is null;

    // The store has no index of the traces, so a trace is looked for in a time (spec 0165, FR-013).
    internal AppError? Refusal() {
        if (TraceId is null) return null;
        if (!WorkflowTraces.IsId(TraceId))
            return AppError.Validation("A trace id has 32 hexadecimal digits.", WorkflowOperationErrors.InvalidRequest);

        return StartedFrom is { } from && StartedBefore is { } before && from < before
               && before - from <= TimeSpan.FromDays(WorkflowsModule.MaxTraceDays)
            ? null
            : AppError.Validation(
                "A filter by trace names the time in which the runs were started: set startedFrom and startedBefore, at most "
                + $"{WorkflowsModule.MaxTraceDays} days apart.", WorkflowOperationErrors.InvalidRequest);
    }

    // Each part that is set, for the audit record of a change by the filter.
    internal void AddTo(IAuditScope audit) {
        if (Workflow is not null) audit.AddDetail("filter.workflow", Workflow);
        if (State is { } state) audit.AddDetail("filter.state", state.ToString());
        if (Key is not null) audit.AddDetail("filter.key", Key);
        if (InTrouble) audit.AddDetail("filter.inTrouble", "true");
        if (StartedFrom is { } startedFrom) audit.AddDetail("filter.startedFrom", Time(startedFrom));
        if (StartedBefore is { } startedBefore) audit.AddDetail("filter.startedBefore", Time(startedBefore));
        if (EndedFrom is { } endedFrom) audit.AddDetail("filter.endedFrom", Time(endedFrom));
        if (EndedBefore is { } endedBefore) audit.AddDetail("filter.endedBefore", Time(endedBefore));
        if (TraceId is not null) audit.AddDetail("filter.traceId", TraceId);
    }

    private static string Time(DateTimeOffset time) => time.ToString("O", CultureInfo.InvariantCulture);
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

    /// <summary>How many runs a page holds: 20 unless set, at most <see cref="WorkflowsModule.MaxPageSize"/>.</summary>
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

/// <summary>
/// How often the next advance of a run in trouble was tried, and when it is tried again (spec 0165, FR-014). The run is open:
/// it ends as failed when its last attempt fails too.
/// </summary>
public sealed record WorkflowRunTrouble {
    /// <summary>The attempts that failed, and the one that runs now if one does.</summary>
    public required int Attempts { get; init; }

    /// <summary>When it is tried again; <see langword="null"/> while an attempt runs.</summary>
    public DateTimeOffset? NextAt { get; init; }
}

/// <summary>A run as <c>workflows.runs.list</c> shows it: never its input, a step's request, answer or error.</summary>
public sealed record WorkflowRunSummary {
    /// <summary>The run's id.</summary>
    public required Guid Id { get; init; }

    /// <summary>The workflow's name the run was stored under.</summary>
    public required string Workflow { get; init; }

    /// <summary>The run's key.</summary>
    public required string Key { get; init; }

    /// <summary>
    /// The tenant the run was started in, for a caller in none; <see langword="null"/> for a run of no tenant, and for a caller
    /// in a tenant, who sees its runs alone.
    /// </summary>
    public string? TenantId { get; init; }

    /// <summary>Where the run stands; <see cref="WorkflowRunState.Stalled"/> for an open run whose steps no longer fit the code.</summary>
    public required WorkflowRunState State { get; init; }

    /// <summary>The advances of the run; the one that runs now counts from its first write.</summary>
    public required int Advances { get; init; }

    /// <summary>When the run was started.</summary>
    public required DateTimeOffset StartedAt { get; init; }

    /// <summary>When the run ended.</summary>
    public DateTimeOffset? EndedAt { get; init; }

    /// <summary>Since when the run is stalled.</summary>
    public DateTimeOffset? StalledAt { get; init; }

    /// <summary>Whether a cancel with undo ended the run before every undo ran (FR-028).</summary>
    public bool UndoIncomplete { get; init; }

    /// <summary>What ended a failed or cancelled run, or what the last advance of a run in trouble failed with.</summary>
    public AppError? Error { get; init; }

    /// <summary>The attempts of a run in trouble, which goes on trying; <see langword="null"/> for every other run.</summary>
    public WorkflowRunTrouble? Trouble { get; init; }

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

/// <summary>
/// The job a step ran as, or runs as (spec 0165, FR-015): what an operator of workflows needs of it, also one who may not look
/// at jobs.
/// </summary>
public sealed record WorkflowStepJob {
    /// <summary>The job's name.</summary>
    public required string Name { get; init; }

    /// <summary>Where the job stands.</summary>
    public required JobState State { get; init; }

    /// <summary>The attempts that started.</summary>
    public required int Attempts { get; init; }

    /// <summary>When the job is due, for one that waits.</summary>
    public DateTimeOffset? DueAt { get; init; }

    /// <summary>The error of its last attempt.</summary>
    public AppError? LastError { get; init; }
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

    /// <summary>
    /// The job the step or undo runs as, whose id is <see cref="StepId"/>; <see langword="null"/> for one that ran in an
    /// advance, and for a job that was deleted after its retention.
    /// </summary>
    public WorkflowStepJob? Job { get; init; }
}

/// <summary>A signal that was sent and that no wait of the run has taken yet (spec 0165, FR-015).</summary>
public sealed record WorkflowKeptSignal {
    /// <summary>The signal's name.</summary>
    public required string Name { get; init; }

    /// <summary>When it was sent.</summary>
    public required DateTimeOffset SentAt { get; init; }

    /// <summary>Its value, which can hold personal data as a step's answer can.</summary>
    public required JsonElement Value { get; init; }
}

/// <summary>Why a run is stalled, and what goes on when somebody accepts the change (spec 0165, FR-015).</summary>
public sealed record WorkflowRunStall {
    /// <summary>The sentence its advance wrote: the step it found and the one the code asked for, or what cannot be read.</summary>
    public required string Reason { get; init; }

    /// <summary>
    /// The place, from 1, of the first record that no longer fits; <see langword="null"/> when the run's input cannot be read,
    /// where accepting the change does not help.
    /// </summary>
    public int? Position { get; init; }

    /// <summary>
    /// The records <c>workflows.runs.acceptChange</c> deletes, in their order: those of them that are steps run again, if the
    /// code still asks for them.
    /// </summary>
    public required IReadOnlyList<string> Repeats { get; init; }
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

    /// <summary>The trace the run was started in, whose spans hold its advances; <see langword="null"/> without tracing.</summary>
    public string? TraceId { get; init; }

    /// <summary>Why and where the run is stalled; <see langword="null"/> for any other run.</summary>
    public WorkflowRunStall? Stall { get; init; }

    /// <summary>Whether a cancel was asked, and the run has not ended yet: it ends at its next advance.</summary>
    public bool CancelRequested { get; init; }

    /// <summary>Whether the run runs its undos: a cancel with undo, or a failure after which the method undoes its steps.</summary>
    public bool Undoing { get; init; }

    /// <summary>The run's records, in the order they were written.</summary>
    public required IReadOnlyList<WorkflowRunStep> Steps { get; init; }

    /// <summary>The signals that arrived before the run waits for them, in the order they were sent.</summary>
    public required IReadOnlyList<WorkflowKeptSignal> KeptSignals { get; init; }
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

/// <summary>Lets a workflow run that failed, was cancelled or is in trouble go on from its record.</summary>
public sealed record RetryRun : IPreviewableRequest {
    /// <summary>The run's id.</summary>
    [Description("The run's id.")]
    public required Guid Id { get; init; }

    /// <inheritdoc />
    [Description("Only answer what would run again, and change nothing.")]
    public bool Preview { get; init; } = false;

    /// <inheritdoc />
    [Description("The previewFingerprint of the preview that was confirmed: the call is refused when it would do something else.")]
    public string? PreviewFingerprint { get; init; } = null;
}

/// <summary>Runs a workflow run again from one of its steps.</summary>
public sealed record RetryRunFrom : IPreviewableRequest {
    /// <summary>The run's id.</summary>
    [Description("The run's id.")]
    public required Guid Id { get; init; }

    /// <summary>The record to run again from, by its name, as <c>workflows.runs.get</c> shows it.</summary>
    [Description("The name of the step to run again from, as workflows.runs.get shows it.")]
    public required string Step { get; init; }

    /// <inheritdoc />
    [Description("Only answer what would run again, and change nothing.")]
    public bool Preview { get; init; } = false;

    /// <inheritdoc />
    [Description("The previewFingerprint of the preview that was confirmed: the call is refused when it would do something else.")]
    public string? PreviewFingerprint { get; init; } = null;
}

/// <summary>What a repair of a run did, or would do: the records it deleted. The run goes on from the first.</summary>
public sealed record RepairedRun : IPreviewOutcome<RepairedRun> {
    /// <summary>The record the run goes on from; <see langword="null"/> when it goes on after its last one.</summary>
    public string? From { get; init; }

    /// <summary>The place, from 1, the run goes on at.</summary>
    public required int Position { get; init; }

    /// <summary>The names of the records it deleted, in their order: these run again.</summary>
    public required IReadOnlyList<string> Deleted { get; init; }

    /// <summary>Whether the run had ended, and waits again.</summary>
    public required bool Reopened { get; init; }

    /// <inheritdoc />
    public string? PreviewFingerprint { get; init; }

    /// <inheritdoc />
    public RepairedRun WithPreviewFingerprint(string? fingerprint) => this with { PreviewFingerprint = fingerprint };
}

/// <summary>Lets a stalled workflow run go on with the code from its first step that does not fit.</summary>
public sealed record AcceptRunChange : IPreviewableRequest {
    /// <summary>The run's id.</summary>
    [Description("The run's id.")]
    public required Guid Id { get; init; }

    /// <inheritdoc />
    [Description("Only answer what would run again, and change nothing.")]
    public bool Preview { get; init; } = false;

    /// <inheritdoc />
    [Description("The previewFingerprint of the preview that was confirmed: the call is refused when it would do something else.")]
    public string? PreviewFingerprint { get; init; } = null;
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
/// at a time: each run with its workflow, key, state (a stalled run as stalled), advances, times, what it waits for, and the
/// error it ended with or is in trouble for, never its input or a step's request, answer or error.
/// </summary>
[Operation(WorkflowsModule.ListRuns, Transports = WorkflowsModule.Transports)]
[Description("Lists the workflow runs that match a filter (workflow, state including stalled, key, in trouble, start and end time, trace), newest first, a page at a time, with what each waits for or fails at.")]
[ProducesError(WorkflowOperationErrors.MalformedCursor, ErrorKind.Validation)]
[ProducesError(WorkflowOperationErrors.InvalidRequest, ErrorKind.Validation)]
[ProducesError(WorkflowOperationErrors.TenantRequired, ErrorKind.Forbidden)]
internal sealed class ListRunsHandler(WorkflowRunBrowser runs, IServiceProvider services)
    : IHandler<ListRuns, Result<WorkflowRunPage>> {
    /// <inheritdoc />
    public async ValueTask<Result<WorkflowRunPage>> HandleAsync(ListRuns query, CancellationToken ct) {
        if (WorkflowOperationErrors.OutsideTenant(services) is { } outside) return outside;
        if (query.Filter?.Refusal() is { } refused) return refused;

        try {
            var (page, waiting, inTrouble) = await runs.ListAsync(query.Filter, query, WorkflowsModule.MaxPageSize, ct)
                .ConfigureAwait(false);
            var showsTenant = TenantLabel.Read(services) is null;
            var items = new WorkflowRunSummary[page.Items.Count];
            for (var i = 0; i < items.Length; i++)
                items[i] = WorkflowRunViews.Summary(page.Items[i], waiting.GetValueOrDefault(page.Items[i].Id),
                    inTrouble.GetValueOrDefault(page.Items[i].Id), showsTenant);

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
/// Reads one workflow run from its stored rows: what the list shows, its input, its trace, its stall, its cancel and undo
/// state, its records in order with their states, times, waits, answers and jobs, and the signals it keeps. No workflow code
/// runs, so a run whose workflow no longer builds is read as well.
/// </summary>
[Operation(WorkflowsModule.GetRun, Transports = WorkflowsModule.Transports)]
[Description("Reads one workflow run by its id from the stored rows: its state, input, what it waits for and until when, its error, its stall, its steps in order with their states, times, answers, errors and jobs, and the signals it keeps.")]
[ProducesError(WorkflowOperationErrors.NotFound, ErrorKind.NotFound)]
[ProducesError(WorkflowOperationErrors.TenantRequired, ErrorKind.Forbidden)]
internal sealed class GetRunHandler(WorkflowRunBrowser runs, IServiceProvider services)
    : IHandler<GetRun, Result<WorkflowRunDetails>> {
    /// <inheritdoc />
    public async ValueTask<Result<WorkflowRunDetails>> HandleAsync(GetRun query, CancellationToken ct) {
        if (WorkflowOperationErrors.OutsideTenant(services) is { } outside) return outside;
        if (await runs.FindAsync(query.Id, ct).ConfigureAwait(false) is not { } found)
            return WorkflowOperationErrors.RunNotFound(query.Id);

        var run = found.Run;
        var open = WorkflowRunStates.IsOpen(run.State);
        var waiting = open ? found.Records.LastOrDefault(static r => r.State == WorkflowStepStates.Waiting) : null;
        return new WorkflowRunDetails {
            Run = WorkflowRunViews.Summary(run, waiting, found.Attempts, TenantLabel.Read(services) is null),
            DueAt = found.DueAt,
            Input = WorkflowRunViews.Json(found.Input),
            TraceId = WorkflowTraces.IdOf(run.TraceParent),
            Stall = WorkflowRunViews.Stall(run, found.Records),
            CancelRequested = open && run.CancelMode is not null,
            Undoing = open && run.Undoing,
            Steps = [.. found.Records.Select(record => WorkflowRunViews.Step(record, found.Jobs.GetValueOrDefault(record.StepId)))],
            KeptSignals = [
                .. found.Signals.Select(static signal => new WorkflowKeptSignal {
                    Name = signal.Name, SentAt = signal.SentOnUtc, Value = WorkflowRunViews.Json(signal.Value)
                })
            ]
        };
    }
}

/// <summary>
/// Cancels a workflow run, with or without the undos of its recorded steps: what
/// <see cref="IWorkflows.CancelAsync(Guid, bool, CancellationToken)"/> does, and its outcome.
/// </summary>
[Operation(WorkflowsModule.CancelRun, Transports = WorkflowsModule.Transports)]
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
/// Lets a workflow run that failed or was cancelled, or an open one in trouble, go on now from its record (spec 0165, FR-017):
/// no step that succeeded runs again, and its last step does when that one failed. A preview names it and changes nothing.
/// </summary>
[Operation(WorkflowsModule.RetryRun, Transports = WorkflowsModule.Transports)]
[Auditable(RequiresTrail = false)]
[Description("Lets one workflow run that failed or was cancelled, or an open one whose last advance failed, go on now from its record: no step that succeeded runs again, and the last step does when it failed.")]
[ProducesError(WorkflowOperationErrors.NotFound, ErrorKind.NotFound)]
[ProducesError(WorkflowOperationErrors.NotRetryable, ErrorKind.Conflict)]
[ProducesError(WorkflowOperationErrors.NothingFailed, ErrorKind.Conflict)]
[ProducesError(WorkflowOperationErrors.Advancing, ErrorKind.Conflict)]
[ProducesError(WorkflowOperationErrors.NewerRun, ErrorKind.Conflict)]
[ProducesError(WorkflowOperationErrors.StepJobOpen, ErrorKind.Conflict)]
[ProducesError(WorkflowOperationErrors.StepUndone, ErrorKind.Conflict)]
[ProducesError(WorkflowOperationErrors.TenantRequired, ErrorKind.Forbidden)]
internal sealed class RetryRunHandler(WorkflowRunRepairs repairs, IAuditScope audit, IServiceProvider services)
    : IHandler<RetryRun, Result<RepairedRun>> {
    /// <inheritdoc />
    public async ValueTask<Result<RepairedRun>> HandleAsync(RetryRun command, CancellationToken ct) {
        audit.SetResourceId(command.Id.ToString());
        if (WorkflowOperationErrors.OutsideTenant(services) is { } outside) return outside;

        var repaired = await repairs.RetryAsync(command.Id, ct).ConfigureAwait(false);
        return WorkflowRunViews.Repaired(repaired, audit);
    }
}

/// <summary>
/// Runs a workflow run again from one of its records: deletes that record and every later one, the waits, delays and
/// undos among them, and lets the run go on from there, reopening a failed or cancelled run. The earlier steps are not
/// run again: their answers stay recorded.
/// </summary>
[Operation(WorkflowsModule.RetryRunFrom, Transports = WorkflowsModule.Transports)]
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
[Operation(WorkflowsModule.AcceptRunChange, Transports = WorkflowsModule.Transports)]
[Auditable(RequiresTrail = false)]
[Description("Lets one stalled workflow run go on with the current code from its first step that no longer fits: deletes the records from there on and makes the run due.")]
[ProducesError(WorkflowOperationErrors.NotFound, ErrorKind.NotFound)]
[ProducesError(WorkflowOperationErrors.NotStalled, ErrorKind.Conflict)]
[ProducesError(WorkflowOperationErrors.NothingToAccept, ErrorKind.Conflict)]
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
[Operation(WorkflowsModule.SignalRun, Transports = WorkflowsModule.Transports)]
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

        var read = Read(workflow, signal, command.Value);
        if (!read.IsSuccess) return read.Error;

        var value = read.Value;

        var outcome = command.Id is { } to
            ? await workflows.SignalStoredAsync(workflow, signal, value, to, ct).ConfigureAwait(false)
            : await workflows.SignalStoredAsync(workflow, signal, value, command.Key!, ct).ConfigureAwait(false);
        audit.AddDetail("outcome", outcome.ToString());
        return new SignalledRun { Outcome = outcome };
    }

    // The value read as the signal's type with the composed host's metadata, and written again as the store keeps a value
    // sent from code. A value that does not read is refused with the members that are missing or wrong, as those of a
    // request are, under the member of this request that holds it.
    private Result<string> Read(WorkflowDescriptor workflow, Signal signal, JsonElement value) {
        var type = json.GetTypeInfo(signal.ValueType);
        var what = $"The value does not read as the value of the signal '{signal.Name}' of the workflow '{workflow.Name}'";
        object? read;
        try {
            read = value.Deserialize(type);
        }
        catch (JsonException ex) {
            return Unreadable($"{what}.", RequestBodyRefusal.Describe(value, type, ex).FieldErrors!);
        }
        catch (Exception ex) when (ex is NotSupportedException or InvalidOperationException or FormatException or ArgumentException) {
            return Unreadable($"{what}.", Whole(RequestBodyRefusal.InvalidValue));
        }

        if (read is null) return Unreadable($"{what}.", Whole(RequestBodyRefusal.NullNotAllowed));

        var bytes = JsonSerializer.SerializeToUtf8Bytes(read, type);
        return bytes.Length > IWorkflowRun.MaxAnswerBytes
            ? Unreadable(
                $"The value of the signal '{signal.Name}' is over the "
                + $"{IWorkflowRun.MaxAnswerBytes.ToString("N0", CultureInfo.InvariantCulture)} bytes (1 MB) a recorded value has.",
                Whole(RequestBodyRefusal.InvalidValue))
            : Encoding.UTF8.GetString(bytes);

        static Dictionary<string, string[]> Whole(string message) => new() { [string.Empty] = [message] };

        // Never a part of the value itself, in the message or beside it.
        static AppError Unreadable(string message, IReadOnlyDictionary<string, string[]> members) {
            return AppError.Validation(message,
                members.ToDictionary(static member => member.Key.Length == 0 || member.Key[0] == '['
                    ? "value" + member.Key
                    : "value." + member.Key, static member => member.Value, StringComparer.Ordinal),
                WorkflowOperationErrors.SignalUnreadable);
        }
    }
}

// What the operations show of a run's rows.
internal static class WorkflowRunViews {
    public static WorkflowRunSummary Summary(WorkflowRunListRow run, WorkflowStepRow? waiting, WorkflowRunAttempts? attempts,
        bool showsTenant) {
        var open = WorkflowRunStates.IsOpen(run.State);
        return new WorkflowRunSummary {
            Id = run.Id,
            Workflow = run.Workflow,
            Key = run.RunKey,
            TenantId = showsTenant && run.TenantId.Length > 0 ? run.TenantId : null,
            State = run.IsStalled ? WorkflowRunState.Stalled : WorkflowRunStates.Of(run.State),
            Advances = run.Advances,
            StartedAt = run.StartedOnUtc,
            EndedAt = run.EndedOnUtc,
            StalledAt = run.IsStalled ? run.StalledOnUtc : null,
            UndoIncomplete = run.UndoIncomplete,
            // A stalled run's last error is from before its stall.
            Error = run.IsStalled ? null : StoredError.Read(run.Error),
            Trouble = attempts is null ? null : new WorkflowRunTrouble { Attempts = attempts.Attempts, NextAt = attempts.NextAt },
            WaitsFor = open && waiting is not null ? Wait(waiting) : null
        };
    }

    public static JsonElement Json(string text) {
        using var document = JsonDocument.Parse(text);
        return document.RootElement.Clone();
    }

    public static WorkflowRunStall? Stall(WorkflowRunListRow run, IReadOnlyList<WorkflowStepRow> records) {
        if (!run.IsStalled) return null;

        return new WorkflowRunStall {
            Reason = run.StallReason ?? "",
            Position = run.StallPosition,
            Repeats = [.. records.Where(record => record.Position >= run.StallPosition).Select(static record => record.Name)]
        };
    }

    public static WorkflowRunStep Step(WorkflowStepRow record, JobInfo? job) {
        return new WorkflowRunStep {
            Name = record.Name,
            Position = record.Position,
            Kind = WorkflowRecordNames.KindOf(record.Name),
            State = WorkflowStepStates.Of(record.State),
            StepId = record.StepId,
            RecordedAt = record.EndedOnUtc,
            Until = record.UntilOnUtc,
            Answer = record.Answer is { } answer ? Json(answer) : null,
            Error = StoredError.Read(record.Error),
            Job = job is null
                ? null
                : new WorkflowStepJob {
                    Name = job.Name, State = job.State, Attempts = job.Attempts, LastError = job.LastError,
                    DueAt = job.State == JobState.Waiting ? job.DueAt : null
                }
        };
    }

    public static Result<RepairedRun> Repaired(Result<WorkflowRunRepair> repaired, IAuditScope audit) {
        if (!repaired.IsSuccess) return repaired.Error;

        var repair = repaired.Value;
        if (repair.From is not null) audit.AddDetail("from", repair.From);
        audit.AddDetail("position", repair.Position.ToString(CultureInfo.InvariantCulture));
        audit.AddDetail("deleted", repair.Deleted.Count.ToString(CultureInfo.InvariantCulture));
        audit.AddDetail("reopened", repair.Reopened ? "true" : "false");
        return new RepairedRun { From = repair.From, Position = repair.Position, Deleted = repair.Deleted, Reopened = repair.Reopened };
    }

    private static WorkflowRunWait Wait(WorkflowStepRow record) {
        return WorkflowRecordNames.KindOf(record.Name) switch {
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

// What a record is, by the mark its name starts with.
internal static class WorkflowRecordNames {
    public static WorkflowRecordKind KindOf(string name) {
        if (name.StartsWith(WorkflowRun.UndoMark, StringComparison.Ordinal)) return WorkflowRecordKind.Undo;
        if (name.StartsWith(WorkflowRun.SignalMark, StringComparison.Ordinal)) return WorkflowRecordKind.Signal;
        return name.StartsWith(WorkflowRun.DelayMark, StringComparison.Ordinal)
            ? WorkflowRecordKind.Delay
            : WorkflowRecordKind.Step;
    }
}

// The trace a run was started in, which its row keeps as a traceparent: 00-{trace id}-{span id}-{flags}.
internal static class WorkflowTraces {
    private const int Start = 3;
    private const int Length = 32;

    public static string? IdOf(string? traceParent) {
        return traceParent is { Length: > Start + Length } ? traceParent.Substring(Start, Length) : null;
    }

    public static bool IsId(string text) => text.Length == Length && text.All(char.IsAsciiHexDigit);
}
