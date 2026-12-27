using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace Elarion.DurableObjects;

/// <summary>
/// The OpenTelemetry instrumentation of durable objects (spec 0074, FR-030): a span per call with the object's name and
/// method, and the time a call waited for its object, by name. Register <see cref="ActivitySourceName"/> and
/// <see cref="MeterName"/> with the host's tracing and metrics providers.
/// </summary>
/// <remarks>
/// <para>
/// <b>Traces.</b> Every call is a span, <c>durable object {name}</c>, under the caller's, with the object's name, the
/// method and an outcome; an alarm's call is under the attempt of its message. Never the key, the state or an argument.
/// </para>
/// <para>
/// <b>Metrics.</b> <see cref="WaitDuration"/> records how long a call that locks its object waited for it, in memory and
/// on its row, by the object's name; <see cref="Calls"/> counts the calls by name and outcome. Their tags are bounded:
/// never the key, the tenant or the method's arguments. Without a listener nothing of the instrumentation runs or
/// allocates.
/// </para>
/// </remarks>
public static class DurableObjectTelemetry {
    /// <summary>The activity source name to register with OpenTelemetry tracing.</summary>
    public const string ActivitySourceName = "Elarion.DurableObjects";

    /// <summary>The meter name to register with OpenTelemetry metrics.</summary>
    public const string MeterName = "Elarion.DurableObjects";

    /// <summary>The tag of the object's stored name.</summary>
    public const string NameTag = "elarion.durable_object.name";

    /// <summary>The tag of the method a call runs: its name, or <c>OnAlarmAsync</c> for an alarm.</summary>
    public const string MethodTag = "elarion.durable_object.method";

    /// <summary>
    /// The tag of a call's outcome: <c>succeeded</c>, <c>failed</c> (the method answered an error), <c>locked</c> (the object
    /// stayed busy longer than the lock timeout) or <c>error</c> (it threw).
    /// </summary>
    public const string OutcomeTag = "elarion.durable_object.outcome";

    /// <summary>The source of the calls' spans.</summary>
    public static readonly ActivitySource Source = new(ActivitySourceName);

    private static readonly Meter MeterInstance = new(MeterName);

    // OTel semconv duration buckets (seconds): a wait for an object ends within the lock timeout, seconds at most.
    private static readonly InstrumentAdvice<double> WaitAdvice = new() {
        HistogramBucketBoundaries = [0.005, 0.01, 0.025, 0.05, 0.075, 0.1, 0.25, 0.5, 0.75, 1, 2.5, 5, 7.5, 10]
    };

    /// <summary>Records how long a call waited for its object, by name; a <c>[ReadsOnly]</c> call waits for nothing.</summary>
    public static readonly Histogram<double> WaitDuration =
        MeterInstance.CreateHistogram<double>(
            "elarion.durable_objects.wait.duration",
            "s",
            "Time a durable object call waited for its object",
            advice: WaitAdvice);

    /// <summary>Counts the calls of objects, by name and outcome.</summary>
    public static readonly Counter<long> Calls =
        MeterInstance.CreateCounter<long>(
            "elarion.durable_objects.calls",
            "{call}",
            "Durable object calls");

    // The outcomes, as constants: a tag value is no allocation.
    internal const string Succeeded = "succeeded";
    internal const string Failed = "failed";
    internal const string Locked = "locked";
    internal const string Error = "error";

    /// <summary>The method name an alarm's call carries.</summary>
    internal const string AlarmMethod = "OnAlarmAsync";

    /// <summary>Starts a call's span under the current activity, or <see langword="null"/> when nobody records this source.</summary>
    internal static Activity? StartCall(string name, string method) {
        if (!Source.HasListeners()) return null;

        var activity = Source.StartActivity($"durable object {name}", ActivityKind.Internal);
        if (activity is null) return null;

        activity.SetTag(NameTag, name);
        activity.SetTag(MethodTag, method);
        return activity;
    }

    /// <summary>Records how a call ended, on its span and in <see cref="Calls"/>, and ends the span.</summary>
    internal static void EndCall(Activity? activity, string name, string outcome, string? error) {
        if (activity is not null) {
            activity.SetTag(OutcomeTag, outcome);
            if (error is not null) activity.SetStatus(ActivityStatusCode.Error, error);
            activity.Dispose();
        }

        if (Calls.Enabled) Calls.Add(1, new TagList { { NameTag, name }, { OutcomeTag, outcome } });
    }

    /// <summary>The timestamp a wait starts at, or 0 when nobody records <see cref="WaitDuration"/>.</summary>
    internal static long StartWait() {
        return WaitDuration.Enabled ? Stopwatch.GetTimestamp() : 0;
    }

    /// <summary>Records the wait that started at <paramref name="started"/>, if it was measured.</summary>
    internal static void EndWait(long started, string name) {
        if (started == 0 || !WaitDuration.Enabled) return;

        WaitDuration.Record(Stopwatch.GetElapsedTime(started).TotalSeconds, new TagList { { NameTag, name } });
    }
}
