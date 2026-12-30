using System.Diagnostics;

namespace Elarion.Agents;

/// <summary>
/// The trace of a task of an independent agent (ADR-0328). Register <see cref="ActivitySourceName"/> with the host's tracing to
/// see the attempts; the trace itself is there without it, because the agent's own work is recognised by it.
/// </summary>
/// <remarks>
/// The trace id of a task is its id. Queues, journals, the in-memory bus and workflows carry the trace of whoever sent a message
/// to whoever handles it, so what an operation of the task led to is found by one look at the primary key.
/// </remarks>
public static class AgentTaskTelemetry {
    /// <summary>The name of the activity source: a span <c>agent task</c> per attempt, linked to what gave the task.</summary>
    public const string ActivitySourceName = "Elarion.Agents";

    private const string SpanName = "agent task";

    internal static readonly ActivitySource Source = new(ActivitySourceName);

    /// <summary>The id a task would have whose trace the current work is in, or <see langword="null"/> without a trace.</summary>
    internal static Guid? PossibleTask() {
        return Activity.Current is { IdFormat: ActivityIdFormat.W3C } current
            ? Guid.ParseExact(current.TraceId.ToHexString(), "N")
            : null;
    }

    /// <summary>Starts the activity of an attempt in the trace of its task, linked to the call of the queue it runs in.</summary>
    internal static Activity StartAttempt(Guid taskId, Guid serviceAccountId, int attempt) {
        var call = Activity.Current;
        // Recorded when the work that gave the task is: a sampler that asks the parent decides for both.
        var parent = TraceOf(taskId, call?.ActivityTraceFlags ?? ActivityTraceFlags.None);
        var activity = Source.HasListeners()
            ? Source.StartActivity(ActivityKind.Internal, parent, links: call is null ? null : [new ActivityLink(call.Context)],
                name: SpanName)
            : null;
        if (activity is null) return Bare(parent);

        activity.SetTag("elarion.agent.task_id", taskId);
        activity.SetTag("elarion.agent.service_account_id", serviceAccountId);
        activity.SetTag("elarion.agent.attempt", attempt);
        return activity;
    }

    internal static void EndAttempt(Activity activity, string outcome, string? error) {
        activity.SetTag("elarion.agent.outcome", outcome);
        if (error is not null) activity.SetStatus(ActivityStatusCode.Error, error);
    }

    /// <summary>
    /// Puts what follows into the trace of a task, for a thread that is not in it; <see langword="null"/> when it is already. A
    /// runtime calls back on threads of its own.
    /// </summary>
    internal static Activity? Enter(ActivityContext trace) {
        return Activity.Current?.TraceId == trace.TraceId ? null : Bare(trace);
    }

    /// <summary>The trace of a task, whose first span has no parent of its own, so the id names one that is nowhere.</summary>
    internal static ActivityContext TraceOf(Guid taskId, ActivityTraceFlags flags = ActivityTraceFlags.None) {
        var id = taskId.ToString("N");
        return new ActivityContext(ActivityTraceId.CreateFromString(id), ActivitySpanId.CreateFromString(id.AsSpan(16)), flags,
            isRemote: true);
    }

    private static Activity Bare(ActivityContext parent) {
        return new Activity(SpanName).SetParentId(parent.TraceId, parent.SpanId, parent.TraceFlags).Start();
    }
}
