using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace Elarion.Jobs;

/// <summary>
/// The OpenTelemetry metrics of durable jobs by the name of the job (spec 0068, FR-048). A job is a message of a queue, so
/// how many wait, how long they wait and the span of each attempt are in <c>Elarion.Queues.QueueTelemetry</c>. Register
/// <see cref="MeterName"/> with the host's metrics provider.
/// </summary>
/// <remarks>
/// The metrics count what committed, once, on the node that wrote it. Their tags are bounded: the job's current name (a
/// former name counts under it), its queue and an outcome; never the key, the command, the tenant or the id. Without a
/// listener nothing of it runs or allocates.
/// </remarks>
public static class JobTelemetry {
    /// <summary>The meter name to register with OpenTelemetry metrics.</summary>
    public const string MeterName = "Elarion.Jobs";

    /// <summary>The tag of the job's current name.</summary>
    public const string NameTag = "elarion.job.name";

    /// <summary>The tag of the job's queue.</summary>
    public const string QueueTag = "elarion.job.queue";

    /// <summary>
    /// The tag of an outcome: <c>succeeded</c>, <c>failed</c>, <c>cancelled</c>, <c>superseded</c> or <c>interrupted</c>
    /// for a job that ended, and also <c>retry</c> or <c>postponed</c> for an attempt whose job waits again.
    /// </summary>
    public const string OutcomeTag = "elarion.job.outcome";

    private static readonly Meter MeterInstance = new(MeterName);

    // OTel semconv duration buckets (seconds), widened to an hour: an attempt is a unit of background work, which may
    // take minutes.
    private static readonly InstrumentAdvice<double> DurationAdvice = new() {
        HistogramBucketBoundaries = [0.005, 0.01, 0.025, 0.05, 0.1, 0.25, 0.5, 1, 2.5, 5, 10, 30, 60, 120, 300, 600, 1800, 3600]
    };

    /// <summary>Jobs that ended, by name, queue and outcome.</summary>
    public static readonly Counter<long> Ended =
        MeterInstance.CreateCounter<long>(
            "elarion.jobs.ended",
            "{job}",
            "Jobs that ended: succeeded, failed, cancelled, superseded or interrupted");

    /// <summary>Attempts that failed and whose job waits for a retry, by name and queue.</summary>
    public static readonly Counter<long> Retried =
        MeterInstance.CreateCounter<long>(
            "elarion.jobs.retried",
            "{attempt}",
            "Job attempts that failed and whose job waits for a retry");

    /// <summary>Attempts that postponed their job (spec 0092), by name and queue.</summary>
    public static readonly Counter<long> PostponedAttempts =
        MeterInstance.CreateCounter<long>(
            "elarion.jobs.postponed",
            "{attempt}",
            "Job attempts that postponed their job");

    /// <summary>How long an attempt ran, by name, queue and outcome.</summary>
    public static readonly Histogram<double> AttemptDuration =
        MeterInstance.CreateHistogram<double>(
            "elarion.jobs.attempt.duration",
            "s",
            "Duration of job attempts",
            advice: DurationAdvice);

    // The outcomes, as constants: a tag value is no allocation.
    internal const string Retry = "retry";
    internal const string Postponed = "postponed";

    /// <summary>Whether anything listens, so nothing is made for the counts of a host without a listener.</summary>
    internal static bool IsObserved => Ended.Enabled || Retried.Enabled || PostponedAttempts.Enabled || AttemptDuration.Enabled;

    internal static void Record(JobMeasure measure) {
        var counter = measure.Outcome switch {
            Retry => Retried,
            Postponed => PostponedAttempts,
            _ => Ended
        };
        var tags = new TagList { { NameTag, measure.Name }, { QueueTag, measure.Queue } };
        if (measure.Elapsed is { } elapsed && AttemptDuration.Enabled) {
            var timed = tags;
            timed.Add(OutcomeTag, measure.Outcome);
            AttemptDuration.Record(elapsed.TotalSeconds, timed);
        }

        if (!counter.Enabled) return;

        if (counter == Ended) tags.Add(OutcomeTag, measure.Outcome);
        counter.Add(1, tags);
    }
}

/// <summary>One count of <see cref="JobTelemetry"/>: a job that ended, or an attempt after which it waits again.</summary>
internal readonly record struct JobMeasure(Guid Id, string Name, string Queue, string Outcome, TimeSpan? Elapsed);
