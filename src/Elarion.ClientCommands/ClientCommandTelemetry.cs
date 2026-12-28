using System.Diagnostics;
using System.Diagnostics.Metrics;
using Elarion.Abstractions.Connections;

namespace Elarion.ClientCommands;

/// <summary>
/// The OpenTelemetry-compatible instrumentation of client commands; a host registers <see cref="MeterName"/> with its metrics.
/// Nothing here has the arguments, the result or the principal of a command.
/// </summary>
public static class ClientCommandTelemetry {
    /// <summary>The meter name to register with OpenTelemetry metrics.</summary>
    public const string MeterName = "Elarion.ClientCommands";

    private static readonly Meter MeterInstance = new(MeterName);

    // Seconds; a command may wait for 30 days.
    private static readonly InstrumentAdvice<double> Advice = new() {
        HistogramBucketBoundaries = [0.1, 0.5, 1, 5, 10, 30, 60, 300, 900, 3600, 21600, 86400, 604800, 2592000]
    };

    /// <summary>
    /// Records how long a client command took from the send to its end, by its declared name (<c>elarion.client_command.name</c>)
    /// and how it ended (<c>elarion.client_command.outcome</c>: <c>succeeded</c>, <c>failed</c>, <c>expired</c> or
    /// <c>cancelled</c>).
    /// </summary>
    public static readonly Histogram<double> Duration = MeterInstance.CreateHistogram(
        "client_command.duration", "s", "How long client commands took from the send to their end", advice: Advice);

    internal static void RecordEnded(LedgerCommand command) {
        if (!Duration.Enabled || command.EndedAt is not { } endedAt) return;

        Duration.Record(Math.Max(0, (endedAt - command.CreatedAt).TotalSeconds), new TagList {
            { "elarion.client_command.name", command.Name }, {
                "elarion.client_command.outcome", command.State switch {
                    ClientCommandState.Succeeded => "succeeded",
                    ClientCommandState.Failed => "failed",
                    ClientCommandState.Cancelled => "cancelled",
                    _ => "expired"
                }
            }
        });
    }
}
