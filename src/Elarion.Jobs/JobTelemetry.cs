using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace Elarion.Jobs;

/// <summary>
/// The OpenTelemetry instrumentation of durable jobs (spec 0068, FR-048): one span per attempt, under the trace that
/// enqueued the job, and metrics by job name. Register <see cref="ActivitySourceName"/> and <see cref="MeterName"/> with
/// the host's tracing and metrics providers.
/// </summary>
/// <remarks>
/// <para>
/// The metrics count what committed, once, on the node that wrote it: a start when its claim committed, an end when the
/// transaction that wrote it committed, the handler's own included, and the ends a sweep or a claim writes for the jobs
/// of a lost run. Their tags are bounded: the job's current name (a former name counts under it), its queue and an
/// outcome; never the key, the command, the tenant or the id, which the span carries instead.
/// </para>
/// <para>
/// <see cref="Waiting"/> is a count of the database, not of the node: every node reports the same number, so it is not
/// summed across nodes. Under a store per tenant it is the sum over the tenant stores the node serves. The worker reads it at an interval outside a write transaction, only while a listener records
/// the instrument; the instrument's callback answers the last read and never queries. Without a listener nothing of
/// the instrumentation runs or allocates.
/// </para>
/// </remarks>
public static class JobTelemetry {
    /// <summary>The activity source name to register with OpenTelemetry tracing.</summary>
    public const string ActivitySourceName = "Elarion.Jobs";

    /// <summary>The meter name to register with OpenTelemetry metrics.</summary>
    public const string MeterName = "Elarion.Jobs";

    /// <summary>The tag of the job's name: its current name, also for a job enqueued under a former one.</summary>
    public const string NameTag = "elarion.job.name";

    /// <summary>The tag of the job's queue.</summary>
    public const string QueueTag = "elarion.job.queue";

    /// <summary>
    /// The tag of an outcome. On <see cref="Ended"/> one of <c>succeeded</c>, <c>failed</c>, <c>cancelled</c>,
    /// <c>superseded</c> and <c>interrupted</c>; on <see cref="AttemptDuration"/> and the attempt's span also
    /// <c>retry</c> (the attempt failed and the job waits for its next one), <c>postponed</c> (the handler answered
    /// <c>JobError.RetryAfter</c>, and the job waits without using up an attempt), <c>requeued</c> (the run was cut off and the
    /// job waits again without using up an attempt) and <c>taken_over</c> (another worker took the job over, and the
    /// attempt changed nothing).
    /// </summary>
    public const string OutcomeTag = "elarion.job.outcome";

    /// <summary>The source of the attempts' spans.</summary>
    public static readonly ActivitySource Source = new(ActivitySourceName);

    private static readonly Meter MeterInstance = new(MeterName);

    // OTel semconv duration buckets (seconds), widened to an hour: an attempt is a unit of background work, which may
    // take minutes.
    private static readonly InstrumentAdvice<double> DurationAdvice = new() {
        HistogramBucketBoundaries = [0.005, 0.01, 0.025, 0.05, 0.1, 0.25, 0.5, 1, 2.5, 5, 10, 30, 60, 120, 300, 600, 1800, 3600]
    };

    // The delay from due to start reaches hours when a queue is full or no worker runs: buckets up to a day.
    private static readonly InstrumentAdvice<double> DelayAdvice = new() {
        HistogramBucketBoundaries = [0.05, 0.1, 0.25, 0.5, 1, 2.5, 5, 10, 30, 60, 120, 300, 600, 1800, 3600, 7200, 14400, 43200, 86400]
    };

    // The last count of each worker of the process, which a host normally has one of.
    private static readonly ConcurrentDictionary<object, Measurement<long>[]> WaitingByWorker = new();

    /// <summary>Counts the attempts that started: the claims that committed, by job name and queue.</summary>
    public static readonly Counter<long> Started =
        MeterInstance.CreateCounter<long>(
            "elarion.jobs.started",
            "{attempt}",
            "Job attempts that started");

    /// <summary>
    /// Counts the jobs that ended, by job name, queue and outcome. A waiting job cancelled inside a transaction the
    /// application began by hand is not counted, because the store cannot tell whether that transaction committed.
    /// </summary>
    public static readonly Counter<long> Ended =
        MeterInstance.CreateCounter<long>(
            "elarion.jobs.ended",
            "{job}",
            "Jobs that ended: succeeded, failed, cancelled, superseded or interrupted");

    /// <summary>Counts the attempts that failed and whose job waits for its next attempt, by job name and queue.</summary>
    public static readonly Counter<long> Retried =
        MeterInstance.CreateCounter<long>(
            "elarion.jobs.retried",
            "{attempt}",
            "Job attempts that failed and whose job waits for a retry");

    /// <summary>
    /// Counts the attempts that postponed their job because its handler answered <c>JobError.RetryAfter</c> (spec 0092), by
    /// job name and queue; none of them is a failed attempt that <see cref="Retried"/> counts.
    /// </summary>
    public static readonly Counter<long> PostponedAttempts =
        MeterInstance.CreateCounter<long>(
            "elarion.jobs.postponed",
            "{attempt}",
            "Job attempts that postponed their job");

    /// <summary>Records the delay from a job's due time to the start of its attempt, in seconds.</summary>
    public static readonly Histogram<double> StartDelay =
        MeterInstance.CreateHistogram<double>(
            "elarion.jobs.start_delay",
            "s",
            "Delay between a job's due time and the start of its attempt",
            advice: DelayAdvice);

    /// <summary>Records the duration of an attempt, in seconds, by job name, queue and outcome.</summary>
    public static readonly Histogram<double> AttemptDuration =
        MeterInstance.CreateHistogram<double>(
            "elarion.jobs.attempt.duration",
            "s",
            "Duration of job attempts",
            advice: DurationAdvice);

    /// <summary>
    /// The jobs that wait, by job name, as the database counts them at the worker's last read: every node reports the
    /// same number, so it is not summed across nodes.
    /// </summary>
    public static readonly ObservableGauge<long> Waiting =
        MeterInstance.CreateObservableGauge(
            "elarion.jobs.waiting",
            static () => WaitingByWorker.Values.SelectMany(static counts => counts),
            "{job}",
            "Jobs that wait, as the database counts them; every node reports the same number, so do not sum it across nodes");

    // The outcomes, as constants: a tag value is no allocation.
    internal const string Succeeded = "succeeded";
    internal const string Failed = "failed";
    internal const string Cancelled = "cancelled";
    internal const string Superseded = "superseded";
    internal const string Interrupted = "interrupted";
    internal const string Retry = "retry";
    internal const string Postponed = "postponed";
    internal const string Requeued = "requeued";
    internal const string TakenOver = "taken_over";

    /// <summary>
    /// Whether a committed end is counted by anyone: <see cref="Ended"/>, or the host's <paramref name="count"/> (the
    /// <see cref="IJobEndCount"/> it registered, resolved once by the store's parts).
    /// </summary>
    internal static bool EndsCounted(IJobEndCount? count) {
        return Ended.Enabled || count is { Enabled: true };
    }

    /// <summary>Whether a listener records the waiting count, so the worker reads it.</summary>
    internal static bool WaitingObserved => Waiting.Enabled;

    /// <summary>
    /// Starts the attempt's span, or, when nobody records this source, a bare activity that only carries the enqueuing
    /// trace, so the spans of the handler's pipeline still join it.
    /// </summary>
    internal static Activity? StartAttempt(JobRow job, string name) {
        var hasParent = ActivityContext.TryParse(job.TraceParent, null, true, out var parent);
        if (Source.HasListeners()) {
            var activity = Source.StartActivity($"job {name}", ActivityKind.Internal, hasParent ? parent : default);
            if (activity is not null) {
                activity.SetTag(NameTag, name);
                activity.SetTag("elarion.job.id", job.Id);
                activity.SetTag("elarion.job.attempt", job.Attempt);
                activity.SetTag(QueueTag, job.Queue);
                return activity;
            }
        }

        return hasParent ? new Activity(ActivitySourceName).SetParentId(job.TraceParent!).Start() : null;
    }

    /// <summary>Records how the attempt ended on its span: the outcome, and an error status when it failed or was taken over.</summary>
    internal static void EndAttempt(Activity? activity, string? outcome, string? error) {
        if (activity is null || activity.Source != Source) return;

        if (outcome is not null) activity.SetTag(OutcomeTag, outcome);
        if (error is not null) activity.SetStatus(ActivityStatusCode.Error, error);
    }

    /// <summary>Records a start that committed and its delay from the due time.</summary>
    internal static void RecordStarted(string name, string queue, TimeSpan delay) {
        if (Started.Enabled) Started.Add(1, new TagList { { NameTag, name }, { QueueTag, queue } });
        if (StartDelay.Enabled)
            StartDelay.Record(Math.Max(0, delay.TotalSeconds), new TagList { { NameTag, name }, { QueueTag, queue } });
    }

    /// <summary>Records what a committed write made of a job: an end, a retry, or nothing for a job that waits again.</summary>
    /// <param name="name">The job's current name.</param>
    /// <param name="queue">The job's queue.</param>
    /// <param name="state">The state the write left the job in.</param>
    /// <param name="failedAttempt">Whether the write ended a failed attempt.</param>
    /// <param name="count">The host's count of job ends beside <see cref="Ended"/>, told every end; or none.</param>
    internal static void RecordWritten(string name, string queue, string state, bool failedAttempt,
        IJobEndCount? count = null) {
        if (EndOutcome(state) is { } outcome) {
            if (Ended.Enabled)
                Ended.Add(1, new TagList { { NameTag, name }, { QueueTag, queue }, { OutcomeTag, outcome } });
            if (count is { Enabled: true }) count.Ended(name, outcome);
            return;
        }

        if (failedAttempt && state == JobStates.Waiting && Retried.Enabled)
            Retried.Add(1, new TagList { { NameTag, name }, { QueueTag, queue } });
    }

    /// <summary>Records an attempt that postponed its job, once that committed.</summary>
    internal static void RecordPostponed(string name, string queue) {
        if (PostponedAttempts.Enabled) PostponedAttempts.Add(1, new TagList { { NameTag, name }, { QueueTag, queue } });
    }

    /// <summary>Records an attempt's duration under its outcome.</summary>
    internal static void RecordAttempt(string name, string queue, string outcome, TimeSpan elapsed) {
        if (AttemptDuration.Enabled)
            AttemptDuration.Record(elapsed.TotalSeconds,
                new TagList { { NameTag, name }, { QueueTag, queue }, { OutcomeTag, outcome } });
    }

    /// <summary>The outcome of an attempt that led its job to <paramref name="state"/>.</summary>
    internal static string AttemptOutcome(string state, bool failed) {
        return EndOutcome(state) ?? (failed ? Retry : Requeued);
    }

    /// <summary>The current name of a stored job's name: a former name counts under it; an unknown name stays as stored.</summary>
    internal static string NameOf(JobCatalog catalog, string stored) {
        return catalog.TryGetByName(stored, out var descriptor) ? descriptor.Name : stored;
    }

    /// <summary>Publishes a worker's last read of the waiting count; the instrument's callback answers it.</summary>
    internal static void PublishWaiting(object worker, IReadOnlyDictionary<string, long> byName) {
        var measurements = new Measurement<long>[byName.Count];
        var index = 0;
        foreach (var (name, count) in byName)
            measurements[index++] = new Measurement<long>(count, new KeyValuePair<string, object?>(NameTag, name));
        WaitingByWorker[worker] = measurements;
    }

    /// <summary>Takes a stopped worker's count out of what the instrument reports.</summary>
    internal static void ForgetWaiting(object worker) {
        WaitingByWorker.TryRemove(worker, out _);
    }

    private static string? EndOutcome(string state) {
        return state switch {
            JobStates.Succeeded => Succeeded,
            JobStates.Failed => Failed,
            JobStates.Cancelled => Cancelled,
            JobStates.Superseded => Superseded,
            JobStates.Interrupted => Interrupted,
            _ => null
        };
    }
}

/// <summary>
/// A count of job ends kept by another package of the host, registered in its container and resolved once by the job
/// store's parts: the workflow store counts the ends of its runs, which are the ends of their jobs, with the job store's
/// guarantee of one count per committed end (spec 0083, FR-048). It is told every committed end of the host's own store and
/// keeps the ones it knows; a host without one is told nothing.
/// </summary>
internal interface IJobEndCount {
    /// <summary>Whether a listener records the count, so the store reads and tells the ends.</summary>
    bool Enabled { get; }

    /// <summary>A job's end committed: its current name, and one of the outcomes of <see cref="JobTelemetry.Ended"/>.</summary>
    void Ended(string name, string outcome);
}
