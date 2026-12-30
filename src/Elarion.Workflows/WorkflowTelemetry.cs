using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace Elarion.Workflows;

/// <summary>
/// The OpenTelemetry instrumentation of workflows (spec 0083, FR-048): a span per advance and per step that does work,
/// under the trace that started the run, and the runs counted by workflow and outcome. Register
/// <see cref="ActivitySourceName"/> and <see cref="MeterName"/> with the host's tracing and metrics providers.
/// </summary>
/// <remarks>
/// <para>
/// <b>Traces.</b> A run keeps the trace context of its start. The span of an advance, <c>workflow {name}</c>, is a child of
/// it, so every advance of a run, before and after a wait of a week, is in the trace of the start; a link names the
/// queue's span of the message that made the run go on, which is in the trace of whoever sent it. Under it each step that does work in the advance is a span:
/// <c>workflow step</c> for a step whose handler runs in the advance, <c>workflow job</c> for the enqueue of a step that runs
/// as a job and for the recording of its answer, <c>workflow wait</c>, <c>workflow delay</c> and <c>workflow undo</c>. A step
/// that a replay answers from its record does nothing and has no span. A step's job is enqueued under the step's span, so
/// its attempt joins the trace too. Spans carry the workflow's name, the run's id, the step's name and place, and an
/// outcome; never the run's key, its input, a request, an answer or an error's details beyond the error's message.
/// </para>
/// <para>
/// <b>Metrics.</b> Their tags are bounded: the workflow's current name, a step's kind and an outcome; never the key, the
/// step's name, the tenant or the id. <see cref="Started"/> counts a start once it committed; <see cref="Ended"/> counts
/// the end of a run once it committed; <see cref="Stalled"/> a
/// run that stalled for a reason it had not stalled for. <see cref="Advances"/> and <see cref="Steps"/> count what the
/// advances did. Without a listener nothing of the instrumentation runs or allocates.
/// </para>
/// </remarks>
public static class WorkflowTelemetry {
    /// <summary>The activity source name to register with OpenTelemetry tracing.</summary>
    public const string ActivitySourceName = "Elarion.Workflows";

    /// <summary>The meter name to register with OpenTelemetry metrics.</summary>
    public const string MeterName = "Elarion.Workflows";

    /// <summary>The tag of the workflow's name: its current name, also for a run stored under a former one.</summary>
    public const string NameTag = "elarion.workflow.name";

    /// <summary>The tag of the run's id, on spans only.</summary>
    public const string RunIdTag = "elarion.workflow.run.id";

    /// <summary>The tag of a step's name or a record's (<c>@signal:approval#1</c>, <c>@delay#1</c>, <c>@undo:deploy</c>), on spans only.</summary>
    public const string StepTag = "elarion.workflow.step";

    /// <summary>The tag of a step's place in its run, from 1, on spans only.</summary>
    public const string PositionTag = "elarion.workflow.step.position";

    /// <summary>The tag of a step's kind: <c>step</c>, <c>job</c>, <c>wait</c>, <c>delay</c> or <c>undo</c>.</summary>
    public const string KindTag = "elarion.workflow.step.kind";

    /// <summary>
    /// The tag of an outcome. On <see cref="Ended"/> one of <c>succeeded</c>, <c>failed</c> and <c>cancelled</c>; on an
    /// advance also <c>waiting</c> (the run waits for a job, a signal or a time), <c>retry</c> (a step failed in a way
    /// trying again may change), <c>error</c> (the method or a step threw; the advance is tried again) and <c>stalled</c>;
    /// on a step <c>succeeded</c>, <c>failed</c>, <c>waiting</c>, <c>timed_out</c>, <c>retry</c>, <c>error</c> and
    /// <c>stopped</c> (the run was asked to stop).
    /// </summary>
    public const string OutcomeTag = "elarion.workflow.outcome";

    /// <summary>The source of the advances' and steps' spans.</summary>
    public static readonly ActivitySource Source = new(ActivitySourceName);

    private static readonly Meter MeterInstance = new(MeterName);

    /// <summary>Counts the runs that started, by workflow, once the start committed; a start that found the open run is none.</summary>
    public static readonly Counter<long> Started =
        MeterInstance.CreateCounter<long>(
            "elarion.workflows.runs.started",
            "{run}",
            "Workflow runs that started");

    /// <summary>Counts the runs that ended, by workflow and outcome, once the end committed.</summary>
    public static readonly Counter<long> Ended =
        MeterInstance.CreateCounter<long>(
            "elarion.workflows.runs.ended",
            "{run}",
            "Workflow runs that ended: succeeded, failed or cancelled");

    /// <summary>Counts the runs that stalled, by workflow: their code no longer fits their record (FR-030).</summary>
    public static readonly Counter<long> Stalled =
        MeterInstance.CreateCounter<long>(
            "elarion.workflows.runs.stalled",
            "{run}",
            "Workflow runs that stalled because their code no longer fits their record");

    /// <summary>Counts the advances of runs, by workflow and how they ended.</summary>
    public static readonly Counter<long> Advances =
        MeterInstance.CreateCounter<long>(
            "elarion.workflows.advances",
            "{advance}",
            "Advances of workflow runs");

    /// <summary>Counts the steps that did work in an advance, by workflow, kind and outcome; a replayed step is none.</summary>
    public static readonly Counter<long> Steps =
        MeterInstance.CreateCounter<long>(
            "elarion.workflows.steps",
            "{step}",
            "Steps of workflow runs that did work");

    // The outcomes and kinds, as constants: a tag value is no allocation.
    internal const string Succeeded = "succeeded";
    internal const string Failed = "failed";
    internal const string Cancelled = "cancelled";
    internal const string Waiting = "waiting";
    internal const string TimedOut = "timed_out";
    internal const string Retry = "retry";
    internal const string Error = "error";
    internal const string StalledOutcome = "stalled";
    internal const string Stopped = "stopped";

    internal const string StepKind = "step";
    internal const string JobKind = "job";
    internal const string WaitKind = "wait";
    internal const string DelayKind = "delay";
    internal const string UndoKind = "undo";

    /// <summary>
    /// Starts an advance's span in the trace of the run's start, linked to the current activity, the queue's call. When nobody
    /// records this source it is a bare activity, so what the steps send is in that trace all the same, or
    /// <see langword="null"/> when the call is in it already.
    /// </summary>
    internal static Activity? StartAdvance(string workflow, Guid runId, int advance, string? traceParent) {
        // The first advance is in the start's trace already, under the queue's call.
        var call = Activity.Current;
        var elsewhere = ActivityContext.TryParse(traceParent, null, true, out var start) && call?.TraceId != start.TraceId;
        var activity = !Source.HasListeners() ? null
            : elsewhere ? Source.StartActivity($"workflow {workflow}", ActivityKind.Internal, start,
                links: call is null ? null : [new ActivityLink(call.Context)])
            : Source.StartActivity($"workflow {workflow}", ActivityKind.Internal);
        if (activity is null) return elsewhere ? new Activity(ActivitySourceName).SetParentId(traceParent!).Start() : null;

        activity.SetTag(NameTag, workflow);
        activity.SetTag(RunIdTag, runId);
        activity.SetTag("elarion.workflow.advance", advance);
        return activity;
    }

    /// <summary>Records how an advance ended, on its span and in <see cref="Advances"/>.</summary>
    internal static void EndAdvance(Activity? activity, string workflow, string outcome, string? error) {
        if (activity is not null) {
            activity.SetTag(OutcomeTag, outcome);
            if (error is not null) activity.SetStatus(ActivityStatusCode.Error, error);
        }

        if (Advances.Enabled) Advances.Add(1, new TagList { { NameTag, workflow }, { OutcomeTag, outcome } });
    }

    /// <summary>Starts a step's span under the advance's, or <see langword="null"/> when nobody records this source.</summary>
    internal static Activity? StartStep(string kind, string workflow, Guid runId, string step, int position) {
        if (!Source.HasListeners()) return null;

        var activity = Source.StartActivity(SpanName(kind), ActivityKind.Internal);
        if (activity is null) return null;

        activity.SetTag(NameTag, workflow);
        activity.SetTag(RunIdTag, runId);
        activity.SetTag(StepTag, step);
        activity.SetTag(PositionTag, position);
        activity.SetTag(KindTag, kind);
        return activity;
    }

    /// <summary>Records how a step ended, on its span and in <see cref="Steps"/>.</summary>
    internal static void EndStep(Activity? activity, string kind, string workflow, string outcome, string? error) {
        if (activity is not null) {
            activity.SetTag(OutcomeTag, outcome);
            if (error is not null) activity.SetStatus(ActivityStatusCode.Error, error);
            activity.Dispose();
        }

        if (Steps.Enabled)
            Steps.Add(1, new TagList { { NameTag, workflow }, { KindTag, kind }, { OutcomeTag, outcome } });
    }

    /// <summary>Records a start that committed.</summary>
    internal static void RecordStarted(string workflow) {
        if (Started.Enabled) Started.Add(1, new TagList { { NameTag, workflow } });
    }

    /// <summary>Records a stall that committed.</summary>
    internal static void RecordStalled(string workflow) {
        if (Stalled.Enabled) Stalled.Add(1, new TagList { { NameTag, workflow } });
    }

    /// <summary>Records the end of a run that committed.</summary>
    internal static void RecordEnded(string workflow, string outcome) {
        if (Ended.Enabled) Ended.Add(1, new TagList { { NameTag, workflow }, { OutcomeTag, outcome } });
    }

    private static string SpanName(string kind) {
        return kind switch {
            JobKind => "workflow job",
            WaitKind => "workflow wait",
            DelayKind => "workflow delay",
            UndoKind => "workflow undo",
            _ => "workflow step"
        };
    }
}
