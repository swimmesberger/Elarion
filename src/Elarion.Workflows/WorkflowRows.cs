using System.Security.Cryptography;
using System.Text;
using Elarion.Abstractions.Jobs;
using Elarion.Abstractions.Workflows;
using Elarion.Jobs;
using Elarion.Sql;

namespace Elarion.Workflows;

/// <summary>A run as <c>elarion_workflow_runs</c> keeps it beside its job (spec 0083).</summary>
[SqlRecord("elarion_workflow_runs")]
internal sealed partial record WorkflowRunRow {
    /// <summary>The run's id, the id of its job.</summary>
    [SqlKey]
    public required Guid Id { get; init; }

    /// <summary>The tenant the run was started in; <c>''</c> for none, so it can be part of the unique index.</summary>
    public required string TenantId { get; init; }

    /// <summary>The workflow's name when the run started: its current name, or a former one after a rename.</summary>
    public required string Workflow { get; init; }

    /// <summary>The key the run was started with.</summary>
    public required string RunKey { get; init; }

    /// <summary>Whether the run is the newest of its workflow, tenant and key: at most one is (FR-006).</summary>
    public required bool Latest { get; init; }

    /// <summary>When the run was started, which <see cref="IWorkflowRun.StartedAt"/> answers in every advance.</summary>
    public required DateTimeOffset StartedOnUtc { get; init; }

    /// <summary>
    /// <see langword="null"/> until the run was cancelled, then <see cref="WorkflowCancelModes.End"/> or
    /// <see cref="WorkflowCancelModes.Undo"/> (FR-028).
    /// </summary>
    public string? CancelMode { get; init; }

    /// <summary>Whether the run began to run its undos (FR-026).</summary>
    public bool Undoing { get; init; }

    /// <summary>Whether an undo failed for good, or the run was cancelled without undo while it ran its undos (FR-027).</summary>
    public bool UndoIncomplete { get; init; }

    /// <summary>Since when the run has stalled for <see cref="StallReason"/>; <see langword="null"/> while it fits (FR-030).</summary>
    public DateTimeOffset? StalledOnUtc { get; init; }

    /// <summary>Why the run stalled: the steps that no longer fit, or the record that no longer reads (FR-030, FR-031).</summary>
    public string? StallReason { get; init; }

    /// <summary>The identity of the build whose advance stalled the run last (<see cref="WorkflowBuild"/>, FR-032).</summary>
    public string? StallBuild { get; init; }

    /// <summary>
    /// The place, from 1, of the first record that no longer fits the code of the advance that stalled the run; what
    /// <c>workflows.runs.acceptChange</c> deletes from (FR-044). <see langword="null"/> while the run fits.
    /// </summary>
    public int? StallPosition { get; init; }
}

/// <summary>How a run was cancelled (spec 0083, FR-028), as <c>elarion_workflow_runs.cancel_mode</c> keeps it.</summary>
internal static class WorkflowCancelModes {
    /// <summary>The run ends as cancelled without running an undo.</summary>
    public const string End = "end";

    /// <summary>The run runs the undos of its recorded steps, then ends as cancelled.</summary>
    public const string Undo = "undo";
}

/// <summary>A recorded step as <c>elarion_workflow_steps</c> keeps it (spec 0083, FR-009).</summary>
[SqlRecord("elarion_workflow_steps")]
internal sealed partial record WorkflowStepRow {
    /// <summary>The run the step belongs to.</summary>
    public required Guid RunId { get; init; }

    /// <summary>The step's place in the run, from 1: the order the steps ran in.</summary>
    public required int Position { get; init; }

    /// <summary>The step's name, unique in the run.</summary>
    public required string Name { get; init; }

    /// <summary>The step's id, the same in every attempt (<see cref="StepIds"/>).</summary>
    public required Guid StepId { get; init; }

    /// <summary>
    /// <see cref="WorkflowStepStates.Succeeded"/> or <see cref="WorkflowStepStates.Failed"/>, or
    /// <see cref="WorkflowStepStates.Waiting"/> for a step that runs as a job which has not ended (FR-012).
    /// </summary>
    public required string State { get; init; }

    /// <summary>The JSON of the handler's success value; <see langword="null"/> for a failed step or a <c>Unit</c>.</summary>
    public string? Answer { get; init; }

    /// <summary>The error of a failed step, as the job store writes an error.</summary>
    public string? Error { get; init; }

    /// <summary>When the answer was recorded; for a waiting step, when it began to wait.</summary>
    public required DateTimeOffset EndedOnUtc { get; init; }

    /// <summary>
    /// The deadline of a wait for a signal or of a delay, recorded when the method first reached it (FR-018, FR-021);
    /// <see langword="null"/> for a step.
    /// </summary>
    public DateTimeOffset? UntilOnUtc { get; init; }

    /// <summary>The columns, for a <c>SELECT</c>.</summary>
    public static readonly SqlStatement Columns = SqlStatement.Verbatim(WorkflowStepRowSqlMapper.Columns.All);

    /// <summary>The step as <see cref="IWorkflows"/> reads it.</summary>
    public WorkflowStepInfo ToInfo() {
        return new WorkflowStepInfo {
            Name = Name,
            Position = Position,
            State = WorkflowStepStates.Of(State),
            StepId = StepId,
            EndedAt = EndedOnUtc,
            Until = UntilOnUtc,
            Answer = Answer,
            Error = JobErrorText.Read(Error)
        };
    }
}

/// <summary>A run joined with its job: what <see cref="IWorkflows"/> answers about it.</summary>
[SqlRecord("elarion_workflow_runs")]
internal sealed partial record WorkflowRunView {
    [SqlKey]
    public required Guid Id { get; init; }

    public required string Workflow { get; init; }

    public required string RunKey { get; init; }

    public required DateTimeOffset StartedOnUtc { get; init; }

    /// <summary>The job's state.</summary>
    public required string State { get; init; }

    /// <summary>The job's attempts: the advances a worker started.</summary>
    public required int Attempt { get; init; }

    /// <summary>The job's last error.</summary>
    public string? Error { get; init; }

    /// <summary>When the job ended.</summary>
    public DateTimeOffset? EndedOnUtc { get; init; }

    /// <summary>Whether an undo of the run did not complete (FR-024, FR-027).</summary>
    public bool UndoIncomplete { get; init; }

    /// <summary>Since when the run has stalled (FR-030).</summary>
    public DateTimeOffset? StalledOnUtc { get; init; }

    /// <summary>Why the run stalled.</summary>
    public string? StallReason { get; init; }

    /// <summary>The columns of a select from the runs (<c>r</c>) joined with their jobs (<c>j</c>).</summary>
    public static readonly SqlStatement JoinedColumns = SqlStatement.Verbatim(
        "r.id, r.workflow, r.run_key, r.started_on_utc, j.state, j.attempt, j.error, j.ended_on_utc, r.undo_incomplete, "
        + "r.stalled_on_utc, r.stall_reason");

    /// <summary>The run with its steps.</summary>
    public WorkflowRunInfo ToInfo(IReadOnlyList<WorkflowStepInfo> steps) {
        // A stall is a state of an open run; an ended run's last stall is no news.
        var stalled = StalledOnUtc is not null && WorkflowStates.IsOpen(State);
        return new WorkflowRunInfo {
            Id = Id,
            Workflow = Workflow,
            Key = RunKey,
            State = stalled ? WorkflowRunState.Stalled : WorkflowStates.Of(State),
            UndoIncomplete = UndoIncomplete,
            Error = JobErrorText.Read(Error),
            Advances = Attempt,
            StartedAt = StartedOnUtc,
            EndedAt = EndedOnUtc,
            StalledAt = stalled ? StalledOnUtc : null,
            StallReason = stalled ? StallReason : null,
            Steps = steps
        };
    }
}

/// <summary>The latest run of a key and the state of its job, which a start reads.</summary>
[SqlRecord("elarion_workflow_runs")]
internal sealed partial record WorkflowLatestRun {
    [SqlKey]
    public required Guid Id { get; init; }

    /// <summary>The job's state; <see langword="null"/> when the job is gone.</summary>
    public string? State { get; init; }
}

/// <summary>A run a signal or a cancel is sent to by its id, with the name it was stored under and its job's state.</summary>
[SqlRecord("elarion_workflow_runs")]
internal sealed partial record WorkflowSignalTarget {
    [SqlKey]
    public required Guid Id { get; init; }

    /// <summary>The workflow's name the run was stored under.</summary>
    public required string Workflow { get; init; }

    /// <summary>The job's state; <see langword="null"/> when the job is gone.</summary>
    public string? State { get; init; }
}

/// <summary>The job of a run a signal is sent to, read under its lock: its state, and its queue for the wake-up.</summary>
[SqlRecord("elarion_jobs")]
internal sealed partial record WorkflowRunJob {
    [SqlKey]
    public required Guid Id { get; init; }

    public required string State { get; init; }

    public required string Queue { get; init; }
}

/// <summary>The states of a recorded step.</summary>
internal static class WorkflowStepStates {
    public const string Succeeded = "succeeded";
    public const string Failed = "failed";

    /// <summary>
    /// A step that runs as a job which has not ended: its record waits for the job's answer (FR-012); or a wait for a
    /// signal or a delay that has not ended (FR-018, FR-021).
    /// </summary>
    public const string Waiting = "waiting";

    /// <summary>A wait for a signal whose timeout passed first: it answered nothing (FR-018).</summary>
    public const string TimedOut = "timed_out";

    /// <summary>The state as <see cref="IWorkflows"/> reads it.</summary>
    public static WorkflowStepState Of(string state) {
        return state switch {
            Succeeded => WorkflowStepState.Succeeded,
            Waiting => WorkflowStepState.Waiting,
            TimedOut => WorkflowStepState.TimedOut,
            _ => WorkflowStepState.Failed
        };
    }
}

/// <summary>A signal a run keeps until a wait answers it, as <c>elarion_workflow_signals</c> holds it (FR-019).</summary>
[SqlRecord("elarion_workflow_signals")]
internal sealed partial record WorkflowSignalRow {
    /// <summary>The order the signals were sent in.</summary>
    [SqlKey]
    public required long Id { get; init; }

    /// <summary>The value's JSON.</summary>
    public required string Value { get; init; }
}

/// <summary>The job a step runs as (FR-012), as the run's advance reads its end: its state, its error and its answer.</summary>
[SqlRecord("elarion_jobs")]
internal sealed partial record WorkflowStepJob {
    [SqlKey]
    public required Guid Id { get; init; }

    /// <summary>The job's name, for the errors that name it.</summary>
    public required string Name { get; init; }

    /// <summary>The job's state.</summary>
    public required string State { get; init; }

    /// <summary>The job's last error, as the job store writes an error.</summary>
    public string? Error { get; init; }

    /// <summary>The JSON of the success value of the job's handler, which the job kept for the run.</summary>
    public string? Answer { get; init; }
}

/// <summary>A run's state, read from its job's (spec 0083, FR-024).</summary>
internal static class WorkflowStates {
    /// <summary>Whether a run whose job is in <paramref name="jobState"/> is open: it waits for an advance or runs one.</summary>
    public static bool IsOpen(string? jobState) {
        return jobState is JobStates.Waiting or JobStates.Running;
    }

    /// <summary>The run's state for its job's.</summary>
    public static WorkflowRunState Of(string jobState) {
        return jobState switch {
            JobStates.Waiting or JobStates.Running => WorkflowRunState.Running,
            JobStates.Succeeded => WorkflowRunState.Succeeded,
            JobStates.Cancelled => WorkflowRunState.Cancelled,
            // Failed, interrupted, superseded: the run ended without its method's success.
            _ => WorkflowRunState.Failed
        };
    }
}

/// <summary>
/// The id of a step (spec 0083, FR-011): the same in every attempt of the step, and so a key the step's handler can hand
/// to another system to make its effect happen once. A version 8 UUID of the SHA-256 of the run's id and the step's
/// name, which every node computes alike.
/// </summary>
internal static class StepIds {
    public static Guid Of(Guid runId, string name) {
        var nameBytes = Encoding.UTF8.GetBytes(name);
        var input = new byte[16 + nameBytes.Length];
        runId.TryWriteBytes(input, bigEndian: true, out _);
        nameBytes.CopyTo(input, 16);
        Span<byte> hash = stackalloc byte[32];
        SHA256.HashData(input, hash);
        var bytes = hash[..16];
        // RFC 9562: version 8 (custom), variant 10xx.
        bytes[6] = (byte)((bytes[6] & 0x0F) | 0x80);
        bytes[8] = (byte)((bytes[8] & 0x3F) | 0x80);
        return new Guid(bytes, bigEndian: true);
    }
}

/// <summary>
/// The jobs of the composed workflows (spec 0083): one per workflow, under its name, which advances its runs, and one per
/// scheduled workflow, under <c>{name}.schedule</c>, which starts its runs (FR-047).
/// </summary>
internal sealed class WorkflowCatalog : IJobDescriptorSource {
    /// <summary>What a workflow's name is followed by in the name of its schedule's job, and in the key of its runs.</summary>
    public const string ScheduleSuffix = ".schedule";

    private readonly Dictionary<Type, (WorkflowDescriptor Workflow, JobDescriptor Job)> _byType = [];
    private readonly Dictionary<string, WorkflowDescriptor> _byName = new(StringComparer.Ordinal);
    // A signal instance and the workflow that declares it; null for one that two workflows share, which neither may send.
    private readonly Dictionary<Signal, WorkflowDescriptor?> _bySignal = new(ReferenceEqualityComparer.Instance);

    public WorkflowCatalog(IEnumerable<WorkflowDescriptor> workflows) {
        ArgumentNullException.ThrowIfNull(workflows);
        var jobs = new List<JobDescriptor>();
        foreach (var workflow in workflows.Distinct()) {
            if (_byType.ContainsKey(workflow.WorkflowType)) continue;

            var job = JobOf(workflow);
            _byType[workflow.WorkflowType] = (workflow, job);
            jobs.Add(job);
            if (ScheduleJobOf(workflow) is { } schedule) jobs.Add(schedule);
            foreach (var name in workflow.Aliases.Prepend(workflow.Name))
                _byName.TryAdd(name, workflow);
            foreach (var signal in workflow.Signals)
                _bySignal[signal] = _bySignal.ContainsKey(signal) ? null : workflow;
        }

        Descriptors = jobs;
    }

    /// <inheritdoc />
    public IReadOnlyList<JobDescriptor> Descriptors { get; }

    /// <summary>The workflow of a class and its job.</summary>
    /// <exception cref="InvalidOperationException">No composed workflow is <paramref name="workflowType"/>.</exception>
    public (WorkflowDescriptor Workflow, JobDescriptor Job) For(Type workflowType) {
        return _byType.TryGetValue(workflowType, out var found)
            ? found
            : throw new InvalidOperationException(
                $"The class '{workflowType.FullName}' is no composed workflow: add [Workflow(\"name\")] to it, implement "
                + "IWorkflow<TInput>, and compose its module and switch it on.");
    }

    /// <summary>The workflow that declares <paramref name="signal"/> (FR-017), and its job.</summary>
    /// <exception cref="InvalidOperationException">No composed workflow declares the signal, or two do.</exception>
    public (WorkflowDescriptor Workflow, JobDescriptor Job) ForSignal(Signal signal) {
        if (!_bySignal.TryGetValue(signal, out var workflow))
            throw new InvalidOperationException(
                $"The signal '{signal.Name}' is declared by no composed workflow: declare it as a public static readonly "
                + "field of its workflow class (public static readonly Signal<Approval> Approval = new(\"approval\")), and "
                + "send that field, so the signal goes to the runs of that workflow.");

        if (workflow is null)
            throw new InvalidOperationException(
                $"The signal '{signal.Name}' is declared by two composed workflows, which share one instance: a signal goes "
                + "to the runs of the one workflow that declares it. Give each workflow a signal of its own.");

        return _byType[workflow.WorkflowType];
    }

    /// <summary>The composed workflows, one per class.</summary>
    public IEnumerable<WorkflowDescriptor> Workflows => _byType.Values.Select(static pair => pair.Workflow);

    /// <summary>Every name and former name of the composed workflows: the stored names the build knows.</summary>
    public string[] KnownNames => [.. _byName.Keys.Order(StringComparer.Ordinal)];

    /// <summary>The workflow of a stored name, current or former.</summary>
    public bool TryGetByName(string name, out WorkflowDescriptor workflow) {
        return _byName.TryGetValue(name, out workflow!);
    }

    /// <summary>The name of the job of a workflow's schedule, which is the schedule's name and the key of its runs (FR-047).</summary>
    public static string ScheduleNameOf(string workflow) => workflow + ScheduleSuffix;

    // FR-047: the job of a workflow's schedule, by every rule of a schedule on a job: its name is its key, so two of its runs
    // never overlap; it is enqueued by the claim's schedule step, listed, paused, resumed and run now as any schedule, under
    // the tenant rules of a schedule. Its command is the input the schedule created, and its dispatch starts the run with
    // the schedule's name as the run's key in its own transaction, which marks the job done (WorkflowScheduleStart). A former
    // name of the workflow is a former name of the job, so a renamed workflow keeps its schedule's row.
    private static JobDescriptor? ScheduleJobOf(WorkflowDescriptor workflow) {
        if (workflow.Schedule is not { } schedule) return null;

        var commandType = workflow.ScheduleCommandType
                          ?? throw new InvalidOperationException(
                              $"The workflow '{workflow.Name}' has a schedule without a ScheduleCommandType: the job of its "
                              + "schedule is known by WorkflowScheduleCommand<TWorkflow> of its class, which the build names.");
        var name = ScheduleNameOf(workflow.Name);
        return new JobDescriptor {
            Name = name,
            Aliases = [.. workflow.Aliases.Select(ScheduleNameOf)],
            Module = workflow.Module,
            HandlerType = workflow.WorkflowType,
            CommandType = commandType,
            RunsInTransaction = true,
            Key = _ => name,
            Schedule = schedule,
            Serialize = workflow.SerializeInput,
            Deserialize = workflow.DeserializeInput,
            DispatchAsync = (services, input, ct) => WorkflowScheduleStart.RunAsync(services, workflow, name, input, ct)
        };
    }

    // A run is a job (spec 0083, FR-002): claimed, leased, retried by the jobs' default policy, kept and purged as any
    // job. The class stands in for the command type, which no enqueue can name, since IJobs takes commands only. No key:
    // the unique index of running keys is global, and the run's own key lives in its row.
    private static JobDescriptor JobOf(WorkflowDescriptor workflow) {
        return new JobDescriptor {
            Name = workflow.Name,
            Aliases = workflow.Aliases,
            Module = workflow.Module,
            HandlerType = workflow.WorkflowType,
            CommandType = workflow.WorkflowType,
            RunsInTransaction = false,
            Serialize = workflow.SerializeInput,
            Deserialize = workflow.DeserializeInput,
            DispatchAsync = (services, input, ct) =>
                ((WorkflowAdvance)services.GetService(typeof(WorkflowAdvance))!).RunAsync(workflow, input, ct)
        };
    }
}
