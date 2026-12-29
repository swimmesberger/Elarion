using System.Collections.Concurrent;
using System.Diagnostics.Metrics;

namespace Elarion.Sql.PostgreSql;

/// <summary>
/// The OpenTelemetry instrumentation of the hints between nodes over PostgreSQL (ADR-0300). Register <see cref="MeterName"/>
/// with the host's provider. A host of one node reports nothing here: it listens to nobody.
/// </summary>
public static class NodeHintTelemetry {
    /// <summary>The meter name to register with OpenTelemetry metrics.</summary>
    public const string MeterName = "Elarion.Hints";

    private static readonly Meter MeterInstance = new(MeterName);

    private static readonly ConcurrentDictionary<PostgreSqlHints, bool> Nodes = new();

    /// <summary>
    /// 1 while the node hears the hints of the others, and 0 while it does not: it then runs the handler of every cached query.
    /// </summary>
    public static readonly ObservableGauge<int> Listening = MeterInstance.CreateObservableGauge("elarion.hints.listening",
        static () => Nodes.Keys.Select(Measure).OfType<int>().Select(static value => new Measurement<int>(value)),
        "{node}", "Whether the node hears the hints of the others");

    /// <summary>Counts the hints that were dropped: not sent for a minute, or too many waited.</summary>
    public static readonly Counter<long> Dropped = MeterInstance.CreateCounter<long>(
        "elarion.hints.dropped", "{hint}", "Hints that were dropped, because they could not be sent for a minute or too many waited");

    /// <summary>What <see cref="Listening"/> says of <paramref name="node"/>, or nothing when it has no listener and so need not hear.</summary>
    internal static int? Measure(PostgreSqlHints node) {
        return !node.ShouldHear ? null : node.IsHearing ? 1 : 0;
    }

    internal static void Add(PostgreSqlHints node) {
        Nodes[node] = true;
    }

    internal static void Remove(PostgreSqlHints node) {
        Nodes.TryRemove(node, out _);
    }
}
