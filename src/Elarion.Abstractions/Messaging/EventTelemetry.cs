using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace Elarion.Abstractions.Messaging;

/// <summary>
/// Central OpenTelemetry-compatible instrumentation for event publishing and consumer dispatch.
/// </summary>
/// <remarks>
/// Both planes and every delivery tier (inline domain dispatch, the in-memory integration pump, the
/// durable bus) emit through this one source/meter, so a host registers
/// <see cref="ActivitySourceName"/> and <see cref="MeterName"/> once. Publish-time trace context is
/// carried across the commit boundary, so an after-commit consumer span stays parented to the
/// operation that published the event; where the durable bus delivers, that span is the message's, of the source of the
/// queues. Tags are bounded: event type name, plane, consumer service
/// type name, and outcome — never event payloads. Runtime packages do not depend on the
/// OpenTelemetry SDK.
/// </remarks>
public static class EventTelemetry {
    /// <summary>The logical activity source name to register with OpenTelemetry tracing.</summary>
    public const string ActivitySourceName = "Elarion.Messaging";

    /// <summary>The logical meter name to register with OpenTelemetry metrics.</summary>
    public const string MeterName = "Elarion.Messaging";

    /// <summary>Shared activity source used by event publish and consumer dispatch spans.</summary>
    public static readonly ActivitySource Source = new(ActivitySourceName);

    private static readonly Meter MeterInstance = new(MeterName);

    // OTel semconv duration buckets (seconds). Without explicit advice the SDK's default
    // boundaries are millisecond-scaled and useless for second-valued histograms.
    private static readonly InstrumentAdvice<double> DurationAdvice = new() {
        HistogramBucketBoundaries = [0.005, 0.01, 0.025, 0.05, 0.075, 0.1, 0.25, 0.5, 0.75, 1, 2.5, 5, 7.5, 10]
    };

    /// <summary>Counts published events by event type and plane.</summary>
    public static readonly Counter<long> PublishCount =
        MeterInstance.CreateCounter<long>(
            "messaging.event.publish.count",
            description: "Total number of events published");

    /// <summary>Counts consumer invocations by event type, consumer, and outcome.</summary>
    public static readonly Counter<long> ConsumerCount =
        MeterInstance.CreateCounter<long>(
            "messaging.consumer.invocation.count",
            description: "Total number of event consumer invocations");

    /// <summary>Records consumer invocation duration in seconds.</summary>
    public static readonly Histogram<double> ConsumerDuration =
        MeterInstance.CreateHistogram<double>(
            "messaging.consumer.invocation.duration",
            "s",
            "Duration of event consumer invocations",
            advice: DurationAdvice);

    /// <summary>Records one published event tagged with bounded event type and plane names.</summary>
    public static void RecordPublish(string eventType, EventPlane plane) {
        PublishCount.Add(1, new TagList {
            { "messaging.event.type", eventType },
            { "messaging.event.plane", plane == EventPlane.Domain ? "domain" : "integration" }
        });
    }

    /// <summary>Records one consumer invocation tagged with bounded event type, consumer, and outcome names.</summary>
    public static void RecordConsumer(string eventType, string consumer, string outcome, TimeSpan elapsed) {
        var tags = new TagList {
            { "messaging.event.type", eventType },
            { "messaging.consumer", consumer },
            { "messaging.consumer.outcome", outcome }
        };
        ConsumerCount.Add(1, tags);
        ConsumerDuration.Record(elapsed.TotalSeconds, tags);
    }
}
