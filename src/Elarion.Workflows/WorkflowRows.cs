using System.Security.Cryptography;
using System.Text;
using Elarion.Abstractions.Workflows;
using Elarion.Sql;
using Elarion.StoredErrorJson;

namespace Elarion.Workflows;

/// <summary>A run as <c>elarion_workflow_runs</c> keeps it (spec 0083).</summary>
[SqlRecord("elarion_workflow_runs")]
internal sealed partial record WorkflowRunRow {
    /// <summary>The run's id.</summary>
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

    /// <summary>The JSON the run was started with.</summary>
    public required string Input { get; init; }

    /// <summary>One of <see cref="WorkflowRunStates"/>.</summary>
    public required string State { get; init; }

    /// <summary>
    /// The advances that started. An advance writes only while the number is its own (<see cref="WorkflowRunStore"/>), so
    /// one that lost its run to another node changes nothing.
    /// </summary>
    public int Advances { get; init; }

    /// <summary>The error the run ended with, or the one its last advance failed with while it runs.</summary>
    public string? Error { get; init; }

    /// <summary>When the run ended.</summary>
    public DateTimeOffset? EndedOnUtc { get; init; }

    /// <summary>The trace the run was started in, which every advance belongs to.</summary>
    public string? TraceParent { get; init; }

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

    /// <summary>The columns, for a <c>SELECT</c> or a <c>RETURNING</c>.</summary>
    public static readonly SqlStatement Columns = SqlStatement.Verbatim(WorkflowRunRowSqlMapper.Columns.All);
}

/// <summary>What a run is read under its lock for: everything but its input, its error and why it stalled.</summary>
[SqlRecord("elarion_workflow_runs")]
internal sealed partial record WorkflowRunHead {
    [SqlKey]
    public required Guid Id { get; init; }

    public required string TenantId { get; init; }

    public required string Workflow { get; init; }

    public required string State { get; init; }

    public required int Advances { get; init; }

    public string? CancelMode { get; init; }

    public bool Undoing { get; init; }

    public DateTimeOffset? StalledOnUtc { get; init; }

    /// <summary>Whether the run waits for an advance or runs one.</summary>
    public bool IsOpen => State == WorkflowRunStates.Running;

    /// <summary>The state as the operations answer it, which tells a stalled run from a running one.</summary>
    public WorkflowRunState ShownState => IsOpen && StalledOnUtc is not null ? WorkflowRunState.Stalled : WorkflowRunStates.Of(State);

    /// <summary>The columns, for a <c>SELECT</c>.</summary>
    public static readonly SqlStatement Columns = SqlStatement.Verbatim(WorkflowRunHeadSqlMapper.Columns.All);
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

    /// <summary>The error of a failed step, as <see cref="StoredError"/> writes it.</summary>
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
            Error = StoredError.Read(Error)
        };
    }
}

/// <summary>What <see cref="IWorkflows"/> answers about a run.</summary>
[SqlRecord("elarion_workflow_runs")]
internal sealed partial record WorkflowRunView {
    [SqlKey]
    public required Guid Id { get; init; }

    public required string Workflow { get; init; }

    public required string RunKey { get; init; }

    public required DateTimeOffset StartedOnUtc { get; init; }

    public required string State { get; init; }

    public required int Advances { get; init; }

    public string? Error { get; init; }

    public DateTimeOffset? EndedOnUtc { get; init; }

    /// <summary>Whether an undo of the run did not complete (FR-024, FR-027).</summary>
    public bool UndoIncomplete { get; init; }

    /// <summary>Since when the run has stalled (FR-030).</summary>
    public DateTimeOffset? StalledOnUtc { get; init; }

    /// <summary>Why the run stalled.</summary>
    public string? StallReason { get; init; }

    /// <summary>The columns, for a <c>SELECT</c>.</summary>
    public static readonly SqlStatement Columns = SqlStatement.Verbatim(WorkflowRunViewSqlMapper.Columns.All);

    /// <summary>The run with its steps.</summary>
    public WorkflowRunInfo ToInfo(IReadOnlyList<WorkflowStepInfo> steps) {
        // A stall is a state of an open run; an ended run's last stall is no news.
        var stalled = StalledOnUtc is not null && WorkflowRunStates.IsOpen(State);
        return new WorkflowRunInfo {
            Id = Id,
            Workflow = Workflow,
            Key = RunKey,
            State = stalled ? WorkflowRunState.Stalled : WorkflowRunStates.Of(State),
            UndoIncomplete = UndoIncomplete,
            Error = StoredError.Read(Error),
            Advances = Advances,
            StartedAt = StartedOnUtc,
            EndedAt = EndedOnUtc,
            StalledAt = stalled ? StalledOnUtc : null,
            StallReason = stalled ? StallReason : null,
            Steps = steps
        };
    }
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

/// <summary>The states of a run, as <c>elarion_workflow_runs.state</c> keeps them (FR-024).</summary>
internal static class WorkflowRunStates {
    /// <summary>The run waits for an advance, or runs one.</summary>
    public const string Running = "running";
    public const string Succeeded = "succeeded";
    public const string Failed = "failed";
    public const string Cancelled = "cancelled";

    /// <summary>Whether a run in <paramref name="state"/> has not ended.</summary>
    public static bool IsOpen(string state) => state == Running;

    /// <summary>The state as <see cref="IWorkflows"/> reads it.</summary>
    public static WorkflowRunState Of(string state) {
        return state switch {
            Running => WorkflowRunState.Running,
            Succeeded => WorkflowRunState.Succeeded,
            Cancelled => WorkflowRunState.Cancelled,
            _ => WorkflowRunState.Failed
        };
    }
}

/// <summary>
/// The id of a step (spec 0083, FR-011): the same in every attempt of the step, and so a key the step's handler can hand
/// to another system to make its effect happen once. A version 7 UUID with the time of the run's id and, in place of the
/// random bits, the SHA-256 of the run's id and the step's name, which every node computes alike.
/// </summary>
/// <remarks>
/// The step's job has this id, and a list of jobs is in the order of their ids: with the run's time in front the job of a step
/// is listed where its run began, and not above or below every other job.
/// </remarks>
internal static class StepIds {
    public static Guid Of(Guid runId, string name) {
        var nameBytes = Encoding.UTF8.GetBytes(name);
        var input = new byte[16 + nameBytes.Length];
        runId.TryWriteBytes(input, bigEndian: true, out _);
        nameBytes.CopyTo(input, 16);
        Span<byte> hash = stackalloc byte[32];
        SHA256.HashData(input, hash);
        var bytes = hash[..16];
        // RFC 9562: the first 48 bits are the time, then version 7, variant 10xx.
        input.AsSpan(0, 6).CopyTo(bytes);
        bytes[6] = (byte)((bytes[6] & 0x0F) | 0x70);
        bytes[8] = (byte)((bytes[8] & 0x3F) | 0x80);
        return new Guid(bytes, bigEndian: true);
    }
}
