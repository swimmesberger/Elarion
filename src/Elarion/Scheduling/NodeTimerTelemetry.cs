using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace Elarion.Scheduling;

/// <summary>
/// The OpenTelemetry instrumentation of node timers (spec 0069, FR-030): one span per run and a count of the runs that
/// failed, by the timer's name. Register <see cref="ActivitySourceName"/> and <see cref="MeterName"/> with the host's
/// tracing and metrics providers.
/// </summary>
/// <remarks>
/// A timer is named by its method (<see cref="Abstractions.Scheduling.NodeTimerDescriptor.Name"/>), a set the build
/// fixes, so the metric's tags stay bounded. Without a listener nothing of the instrumentation runs or allocates.
/// </remarks>
public static class NodeTimerTelemetry {
    /// <summary>The activity source name to register with OpenTelemetry tracing.</summary>
    public const string ActivitySourceName = "Elarion.NodeTimers";

    /// <summary>The meter name to register with OpenTelemetry metrics.</summary>
    public const string MeterName = "Elarion.NodeTimers";

    /// <summary>The tag of the timer's name: the full name of its method's type and the method.</summary>
    public const string NameTag = "elarion.node_timer.name";

    /// <summary>The tag of a run's outcome on its span: <c>succeeded</c>, <c>failed</c> or <c>cancelled</c>.</summary>
    public const string OutcomeTag = "elarion.node_timer.outcome";

    /// <summary>The source of the runs' spans.</summary>
    public static readonly ActivitySource Source = new(ActivitySourceName);

    private static readonly Meter MeterInstance = new(MeterName);

    /// <summary>Counts the runs that threw, by timer name.</summary>
    public static readonly Counter<long> Failed =
        MeterInstance.CreateCounter<long>(
            "elarion.node_timers.failed",
            "{run}",
            "Node timer runs that failed");

    internal static Activity? StartRun(string name) {
        if (!Source.HasListeners()) return null;

        var activity = Source.StartActivity($"node timer {name}", ActivityKind.Internal);
        activity?.SetTag(NameTag, name);
        return activity;
    }

    internal static void RecordFailure(string name) {
        if (Failed.Enabled) Failed.Add(1, new KeyValuePair<string, object?>(NameTag, name));
    }
}
