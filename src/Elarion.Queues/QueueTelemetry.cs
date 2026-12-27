using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using Elarion.Abstractions.Queues;

namespace Elarion.Queues;

/// <summary>
/// The OpenTelemetry instrumentation of the queues (FR-028): a span per call of a consumer, under the trace that sent its
/// message or linked to those that sent its batch, and metrics by queue. Register <see cref="ActivitySourceName"/> and
/// <see cref="MeterName"/> with the host's providers.
/// </summary>
/// <remarks>
/// The metrics count what committed, on the node that wrote it. <see cref="Waiting"/> is a count of the database: every node
/// reports the same number, so it is not summed across nodes. The worker reads it only while a listener records it.
/// </remarks>
public static class QueueTelemetry {
    /// <summary>The activity source name to register with OpenTelemetry tracing.</summary>
    public const string ActivitySourceName = "Elarion.Queues";

    /// <summary>The meter name to register with OpenTelemetry metrics.</summary>
    public const string MeterName = "Elarion.Queues";

    /// <summary>The tag of the queue.</summary>
    public const string QueueTag = "elarion.queue.name";

    /// <summary>The tag of the message's name, on spans.</summary>
    public const string MessageTag = "elarion.queue.message";

    /// <summary>
    /// The tag of an outcome: <c>done</c>, <c>dead</c>, <c>worker_lost</c>, <c>cancelled</c>, <c>superseded</c> or <c>expired</c>
    /// on <see cref="Ended"/>; <c>done</c> or <c>failed</c> on a call.
    /// </summary>
    public const string OutcomeTag = "elarion.queue.outcome";

    /// <summary>The source of the calls' spans.</summary>
    public static readonly ActivitySource Source = new(ActivitySourceName);

    private static readonly Meter MeterInstance = new(MeterName);

    private static readonly InstrumentAdvice<double> DurationAdvice = new() {
        HistogramBucketBoundaries = [0.005, 0.01, 0.025, 0.05, 0.1, 0.25, 0.5, 1, 2.5, 5, 10, 30, 60, 120, 300, 600, 1800, 3600]
    };

    private static readonly InstrumentAdvice<double> DelayAdvice = new() {
        HistogramBucketBoundaries = [0.005, 0.01, 0.05, 0.1, 0.25, 0.5, 1, 2.5, 5, 10, 30, 60, 300, 600, 1800, 3600, 14400, 43200, 86400]
    };

    private static readonly ConcurrentDictionary<object, Measurement<long>[]> WaitingByWorker = new();

    /// <summary>Counts the messages a worker claimed, or a consumer outside the application took, by queue.</summary>
    public static readonly Counter<long> Started = MeterInstance.CreateCounter<long>(
        "elarion.queues.started", "{message}", "Messages a worker claimed or a consumer outside took");

    /// <summary>Counts the messages that ended, by queue and outcome.</summary>
    public static readonly Counter<long> Ended = MeterInstance.CreateCounter<long>(
        "elarion.queues.ended", "{message}", "Messages that ended: done, dead, worker_lost, cancelled, superseded or expired");

    /// <summary>Counts the failed attempts whose message waits for its next one, by queue.</summary>
    public static readonly Counter<long> Retried = MeterInstance.CreateCounter<long>(
        "elarion.queues.retried", "{attempt}", "Failed attempts whose message is tried again");

    /// <summary>Records the time from a message's due time to its claim, in seconds, by queue.</summary>
    public static readonly Histogram<double> StartDelay = MeterInstance.CreateHistogram(
        "elarion.queues.start_delay", "s", "Delay between a message's due time and its claim", advice: DelayAdvice);

    /// <summary>Records how long a call of a consumer took, in seconds, by queue and outcome.</summary>
    public static readonly Histogram<double> CallDuration = MeterInstance.CreateHistogram(
        "elarion.queues.call.duration", "s", "Duration of the calls of consumers", advice: DurationAdvice);

    /// <summary>The messages that wait, by queue, as the database counted them at the worker's last read.</summary>
    public static readonly ObservableGauge<long> Waiting = MeterInstance.CreateObservableGauge(
        "elarion.queues.waiting", static () => WaitingByWorker.Values.SelectMany(static counts => counts), "{message}",
        "Messages that wait, as the database counts them; every node reports the same number, so do not sum it across nodes");

    internal static bool WaitingObserved => Waiting.Enabled;

    internal static void PublishWaiting(object worker, IReadOnlyDictionary<string, long> waiting) {
        WaitingByWorker[worker] = [
            .. waiting.Select(static queue => new Measurement<long>(queue.Value, new KeyValuePair<string, object?>(QueueTag, queue.Key)))
        ];
    }

    internal static void ForgetWaiting(object worker) {
        WaitingByWorker.TryRemove(worker, out _);
    }

    // Without a listener a bare activity still carries the sender's trace, so the spans of the handler's pipeline join it.
    internal static Activity? StartCall(IReadOnlyList<MessageRow> messages) {
        var first = messages[0];
        var single = messages.Count == 1;
        var parent = default(ActivityContext);
        var hasParent = single && ActivityContext.TryParse(first.TraceParent, null, true, out parent);
        if (Source.HasListeners()) {
            IEnumerable<ActivityLink>? links = single
                ? null
                : messages.Select(static row => row.TraceParent).Distinct(StringComparer.Ordinal)
                    .Select(static trace => ActivityContext.TryParse(trace, null, true, out var context) ? context : default)
                    .Where(static context => context != default).Select(static context => new ActivityLink(context)).ToArray();
            if (Source.StartActivity(ActivityKind.Consumer, parent, links: links, name: $"queue {first.Name}") is { } activity) {
                activity.SetTag(QueueTag, first.Queue);
                activity.SetTag(MessageTag, first.Name);
                activity.SetTag("elarion.queue.attempt", messages.Max(static row => row.Attempt));
                activity.SetTag("elarion.queue.batch_size", messages.Count);
                if (single) activity.SetTag("elarion.queue.message_id", first.Id);
                return activity;
            }
        }

        return hasParent ? new Activity(ActivitySourceName).SetParentId(first.TraceParent!).Start() : null;
    }

    internal static void EndCall(Activity? activity, string queue, TimeSpan duration, string? error) {
        var outcome = error is null ? "done" : "failed";
        if (activity?.Source == Source) {
            activity.SetTag(OutcomeTag, outcome);
            if (error is not null) activity.SetStatus(ActivityStatusCode.Error, error);
        }

        if (CallDuration.Enabled) CallDuration.Record(duration.TotalSeconds, new TagList { { QueueTag, queue }, { OutcomeTag, outcome } });
    }

    internal static void RecordStarted(IReadOnlyList<MessageRow> messages, DateTimeOffset now) {
        if (messages.Count == 0) return;

        if (Started.Enabled) Started.Add(messages.Count, new KeyValuePair<string, object?>(QueueTag, messages[0].Queue));
        if (!StartDelay.Enabled) return;

        foreach (var row in messages)
            StartDelay.Record(Math.Max(0, (now - row.DueOnUtc).TotalSeconds), new KeyValuePair<string, object?>(QueueTag, row.Queue));
    }

    internal static string NameOf(MessageOutcome outcome) {
        return outcome switch {
            MessageOutcome.Done => "done",
            MessageOutcome.Dead => "dead",
            MessageOutcome.WorkerLost => "worker_lost",
            MessageOutcome.Cancelled => "cancelled",
            MessageOutcome.Expired => "expired",
            _ => "superseded"
        };
    }
}

/// <summary>What one transaction does to messages, counted once it committed.</summary>
internal sealed class MessageTally(object? request = null) {
    private readonly Dictionary<(string Queue, MessageOutcome Outcome), int> _ended = [];
    private readonly Dictionary<string, int> _retried = new(StringComparer.Ordinal);

    /// <summary>What the consumer opened for the call that ends the messages, or null without one.</summary>
    public object? Request => request;

    public void Ended(MessageRow row, MessageOutcome outcome) {
        if (!QueueTelemetry.Ended.Enabled) return;

        var key = (row.Queue, outcome);
        _ended[key] = _ended.GetValueOrDefault(key) + 1;
    }

    public void Retried(MessageRow row) {
        if (QueueTelemetry.Retried.Enabled) _retried[row.Queue] = _retried.GetValueOrDefault(row.Queue) + 1;
    }

    public void Forget() {
        _ended.Clear();
        _retried.Clear();
    }

    public void Record() {
        foreach (var ((queue, outcome), count) in _ended)
            QueueTelemetry.Ended.Add(count,
                new TagList { { QueueTelemetry.QueueTag, queue }, { QueueTelemetry.OutcomeTag, QueueTelemetry.NameOf(outcome) } });
        foreach (var (queue, count) in _retried)
            QueueTelemetry.Retried.Add(count, new KeyValuePair<string, object?>(QueueTelemetry.QueueTag, queue));
        Forget();
    }
}
