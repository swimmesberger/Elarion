using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace Elarion.Journals;

/// <summary>
/// The OpenTelemetry instrumentation of the journals (ADR-0275): a span per call of a consumer, under the trace that appended
/// its entry or linked to those that appended its batch, and metrics by journal and consumer. Register
/// <see cref="ActivitySourceName"/> and <see cref="MeterName"/> with the host's providers. What a consumer failed for is a
/// message of its private queue and counted there.
/// </summary>
/// <remarks>
/// <see cref="Behind"/> is read from the database: every node reports the same number, so it is not summed across nodes. The
/// worker reads it only while a listener records it.
/// </remarks>
public static class JournalTelemetry {
    /// <summary>The activity source name to register with OpenTelemetry tracing.</summary>
    public const string ActivitySourceName = "Elarion.Journals";

    /// <summary>The meter name to register with OpenTelemetry metrics.</summary>
    public const string MeterName = "Elarion.Journals";

    /// <summary>The tag of the journal.</summary>
    public const string JournalTag = "elarion.journal.name";

    /// <summary>The tag of the consumer.</summary>
    public const string ConsumerTag = "elarion.journal.consumer";

    /// <summary>
    /// The tag of an outcome: <c>done</c>, <c>failed</c> or <c>followed</c>, which is an entry that the private
    /// queue got behind a failed one of its key or for a role of another node, on <see cref="Handled"/>; <c>done</c> or
    /// <c>failed</c> on a call.
    /// </summary>
    public const string OutcomeTag = "elarion.journal.outcome";

    /// <summary>The source of the calls' spans.</summary>
    public static readonly ActivitySource Source = new(ActivitySourceName);

    private static readonly Meter MeterInstance = new(MeterName);

    private static readonly InstrumentAdvice<double> DurationAdvice = new() {
        HistogramBucketBoundaries = [0.005, 0.01, 0.025, 0.05, 0.1, 0.25, 0.5, 1, 2.5, 5, 10, 30, 60, 120, 300, 600]
    };

    private static readonly ConcurrentDictionary<object, Measurement<long>[]> BehindByWorker = new();

    /// <summary>Counts the entries this node appended, by journal; also those whose transaction rolled back.</summary>
    public static readonly Counter<long> Appended = MeterInstance.CreateCounter<long>(
        "elarion.journals.appended", "{entry}", "Entries appended");

    /// <summary>Counts the entries a consumer's position moved over, by consumer and outcome.</summary>
    public static readonly Counter<long> Handled = MeterInstance.CreateCounter<long>(
        "elarion.journals.handled", "{entry}", "Entries consumed: done, failed or followed");

    /// <summary>Records how long a call of a consumer took, in seconds, by consumer and outcome.</summary>
    public static readonly Histogram<double> CallDuration = MeterInstance.CreateHistogram(
        "elarion.journals.call.duration", "s", "Duration of the calls of consumers", advice: DurationAdvice);

    /// <summary>The streams this node serves, by journal.</summary>
    public static readonly UpDownCounter<long> Readers = MeterInstance.CreateUpDownCounter<long>(
        "elarion.journals.readers", "{stream}", "Open streams of a journal");

    /// <summary>How many entries of its journal lie between a consumer and the end, by consumer.</summary>
    public static readonly ObservableGauge<long> Behind = MeterInstance.CreateObservableGauge(
        "elarion.journals.behind", static () => BehindByWorker.Values.SelectMany(static counts => counts), "{entry}",
        "Entries between a consumer and the journal's end; every node reports the same number, so do not sum it across nodes");

    internal static void Reads(string journal, int change) {
        Readers.Add(change, new KeyValuePair<string, object?>(JournalTag, journal));
    }

    internal static bool BehindObserved => Behind.Enabled;

    internal static void PublishBehind(object worker, IReadOnlyDictionary<string, long> behind) {
        BehindByWorker[worker] = [
            .. behind.Select(static consumer => new Measurement<long>(consumer.Value, new KeyValuePair<string, object?>(ConsumerTag, consumer.Key)))
        ];
    }

    internal static void ForgetBehind(object worker) {
        BehindByWorker.TryRemove(worker, out _);
    }

    internal static void RecordAppended(string journal, int entries) {
        if (Appended.Enabled) Appended.Add(entries, new KeyValuePair<string, object?>(JournalTag, journal));
    }

    internal static void RecordHandled(string consumer, string outcome, int entries) {
        if (entries > 0 && Handled.Enabled) Handled.Add(entries, new TagList { { ConsumerTag, consumer }, { OutcomeTag, outcome } });
    }

    // Without a listener a bare activity still carries the trace of the append, so the spans of the handler's pipeline join it.
    internal static Activity? StartCall(string consumer, string journal, IReadOnlyList<EntryRow> entries) {
        var single = entries.Count == 1;
        var parent = default(ActivityContext);
        var hasParent = single && ActivityContext.TryParse(entries[0].TraceParent, null, true, out parent);
        if (Source.HasListeners()) {
            IEnumerable<ActivityLink>? links = single
                ? null
                : entries.Select(static entry => entry.TraceParent).Distinct(StringComparer.Ordinal)
                    .Select(static trace => ActivityContext.TryParse(trace, null, true, out var context) ? context : default)
                    .Where(static context => context != default).Select(static context => new ActivityLink(context)).ToArray();
            if (Source.StartActivity(ActivityKind.Consumer, parent, links: links, name: $"journal {consumer}") is { } activity) {
                activity.SetTag(ConsumerTag, consumer);
                activity.SetTag(JournalTag, journal);
                activity.SetTag("elarion.journal.batch_size", entries.Count);
                activity.SetTag("elarion.journal.number", entries[^1].Number);
                return activity;
            }
        }

        return hasParent ? new Activity(ActivitySourceName).SetParentId(entries[0].TraceParent!).Start() : null;
    }

    internal static void EndCall(Activity? activity, string consumer, TimeSpan duration, string? error) {
        var outcome = error is null ? "done" : "failed";
        if (activity?.Source == Source) {
            activity.SetTag(OutcomeTag, outcome);
            if (error is not null) activity.SetStatus(ActivityStatusCode.Error, error);
        }

        if (CallDuration.Enabled)
            CallDuration.Record(duration.TotalSeconds, new TagList { { ConsumerTag, consumer }, { OutcomeTag, outcome } });
    }
}
