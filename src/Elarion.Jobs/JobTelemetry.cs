using System.Diagnostics;

namespace Elarion.Jobs;

/// <summary>
/// The job worker's trace source: one span per attempt, parented on the trace that enqueued the job, so the handler's
/// own span and everything it calls continue that trace on any node and after a restart (FR-017).
/// </summary>
internal static class JobTelemetry {
    /// <summary>The name of the <see cref="ActivitySource"/>.</summary>
    public const string ActivitySourceName = "Elarion.Jobs";

    internal static readonly ActivitySource Source = new(ActivitySourceName);

    /// <summary>
    /// Starts the attempt's span, or, when nobody records this source, a bare activity that only carries the enqueuing
    /// trace, so the spans of the handler's pipeline still join it.
    /// </summary>
    internal static Activity? StartAttempt(JobRow job) {
        var hasParent = ActivityContext.TryParse(job.TraceParent, null, true, out var parent);
        if (Source.HasListeners()) {
            var activity = Source.StartActivity($"job {job.Name}", ActivityKind.Internal, hasParent ? parent : default);
            if (activity is not null) {
                activity.SetTag("elarion.job.name", job.Name);
                activity.SetTag("elarion.job.id", job.Id);
                activity.SetTag("elarion.job.attempt", job.Attempt);
                activity.SetTag("elarion.job.queue", job.Queue);
                return activity;
            }
        }

        return hasParent ? new Activity(ActivitySourceName).SetParentId(job.TraceParent!).Start() : null;
    }
}
