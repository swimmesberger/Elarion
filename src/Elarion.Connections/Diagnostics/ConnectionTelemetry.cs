using System.Diagnostics;
using System.Diagnostics.Metrics;
using Elarion.Abstractions.Connections;

namespace Elarion.Connections.Diagnostics;

/// <summary>
/// Central OpenTelemetry-compatible instrumentation for client connections. Signals are collected only when
/// a host registers <see cref="MeterName"/> and <see cref="ActivitySourceName"/> with its OpenTelemetry providers; without listeners every call
/// site is a no-op.
/// </summary>
/// <remarks>
/// Tags stay <b>bounded</b> per the framework telemetry rules: the transport name (a handful of adapters),
/// never connection ids or principal ids — high-cardinality identity belongs on spans, and per-message
/// spans are the codec's/adapter's business (the kernel never sees individual messages). A client call is the exception
/// the kernel does see: its span has the declared name and how it ended, never its arguments or its answer.
/// </remarks>
public static class ConnectionTelemetry {
    /// <summary>The meter name to register with OpenTelemetry metrics.</summary>
    public const string MeterName = "Elarion.Connections";

    /// <summary>The activity source name to register with OpenTelemetry tracing, for the client calls.</summary>
    public const string ActivitySourceName = "Elarion.Connections";

    private static readonly ActivitySource Source = new(ActivitySourceName);
    private static readonly Meter MeterInstance = new(MeterName);

    // Seconds; a call ends within a minute.
    private static readonly InstrumentAdvice<double> CallAdvice = new() {
        HistogramBucketBoundaries = [0.005, 0.01, 0.025, 0.05, 0.075, 0.1, 0.25, 0.5, 0.75, 1, 2.5, 5, 7.5, 10, 30, 60]
    };

    /// <summary>
    /// Records how long callers waited for a client call, by its declared name (<c>elarion.client_call.name</c>) and how it
    /// ended (<c>elarion.client_call.outcome</c>: <c>answered</c>, <c>cancelled</c> or one of
    /// <see cref="ClientCallErrorCodes"/>).
    /// </summary>
    public static readonly Histogram<double> CallDuration =
        MeterInstance.CreateHistogram<double>(
            "client_call.duration",
            "s",
            "How long callers waited for a client call",
            advice: CallAdvice);

    /// <summary>Tracks currently registered client connections by transport.</summary>
    public static readonly UpDownCounter<long> ActiveConnections =
        MeterInstance.CreateUpDownCounter<long>(
            "connection.active",
            description: "Number of currently registered client connections");

    /// <summary>Counts connection registrations by transport.</summary>
    public static readonly Counter<long> OpenedCount =
        MeterInstance.CreateCounter<long>(
            "connection.opened",
            description: "Total number of client connections registered");

    /// <summary>Counts connection unregistrations by transport and by how the connection ended
    /// (<c>elarion.connection.end</c>: <c>requested</c>, <c>replaced</c>, <c>revoked</c>, <c>server_stopping</c>,
    /// <c>client</c> or <c>failure</c>).</summary>
    public static readonly Counter<long> ClosedCount =
        MeterInstance.CreateCounter<long>(
            "connection.closed",
            description: "Total number of client connections unregistered");

    /// <summary>Tracks live client-event subscriptions served over connections (the bridge's pumps).</summary>
    public static readonly UpDownCounter<long> ActiveEventSubscriptions =
        MeterInstance.CreateUpDownCounter<long>(
            "connection.event_subscriptions.active",
            description: "Number of live client-event subscriptions delivered over connections");

    /// <summary>Counts identity promotion attempts by transport and bounded outcome
    /// (<c>promoted</c>/<c>already_authenticated</c>/<c>not_found</c>).</summary>
    public static readonly Counter<long> IdentityPromotions =
        MeterInstance.CreateCounter<long>(
            "connection.identity_promotions",
            description: "Total number of connection identity promotion attempts by outcome");

    internal static Activity? StartCall(string name) {
        var activity = Source.StartActivity("client_call " + name, ActivityKind.Client);
        activity?.SetTag("elarion.client_call.name", name);
        return activity;
    }

    internal static void RecordCall(Activity? activity, string name, string? code, TimeSpan duration) {
        var outcome = code ?? "answered";
        activity?.SetTag("elarion.client_call.outcome", outcome);
        if (code is not null) activity?.SetStatus(ActivityStatusCode.Error, code);
        CallDuration.Record(duration.TotalSeconds, new TagList {
            { "elarion.client_call.name", name }, { "elarion.client_call.outcome", outcome }
        });
    }

    internal static void RecordPromotion(string transport, ClientConnectionPromotionStatus status) {
        IdentityPromotions.Add(1, new TagList {
            { "elarion.connection.transport", transport }, {
                "elarion.connection.promotion.outcome", status switch {
                    ClientConnectionPromotionStatus.Promoted => "promoted",
                    ClientConnectionPromotionStatus.AlreadyAuthenticated => "already_authenticated",
                    _ => "not_found"
                }
            }
        });
    }

    internal static void RecordOpened(string transport) {
        var tags = new TagList { { "elarion.connection.transport", transport } };
        OpenedCount.Add(1, tags);
        ActiveConnections.Add(1, tags);
    }

    internal static void RecordClosed(string transport, ClientConnectionEnd end) {
        ClosedCount.Add(1, new TagList {
            { "elarion.connection.transport", transport }, {
                "elarion.connection.end", end switch {
                    { CloseReason: ClientConnectionCloseReason.Replaced } => "replaced",
                    { CloseReason: ClientConnectionCloseReason.Revoked } => "revoked",
                    { CloseReason: ClientConnectionCloseReason.ServerStopping } => "server_stopping",
                    { CloseReason: not null } => "requested",
                    { Failure: not null } => "failure",
                    _ => "client"
                }
            }
        });
        // Without the end: a gauge goes down on the series it went up on.
        ActiveConnections.Add(-1, new TagList { { "elarion.connection.transport", transport } });
    }
}
