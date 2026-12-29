using System.Globalization;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;

namespace Elarion.Queues;

/// <summary>
/// How a node runs the messages of the queues (ADR-0275). The worker reads everything but <see cref="RunWorker"/> at every
/// claim, so a change of the configuration applies without a restart.
/// </summary>
/// <example>
/// <code>
/// "Elarion": { "Queues": { "MaxConcurrency": 20, "ByName": { "mail.send": { "AcrossNodes": 5, "Priority": 10 } } } }
/// </code>
/// </example>
public sealed class QueuesOptions {
    /// <summary>The section of the host's configuration.</summary>
    public const string SectionName = "Elarion:Queues";

    /// <summary>Whether this node runs messages; it can send them either way.</summary>
    public bool RunWorker { get; set; } = true;

    /// <summary>How many calls of handlers run at once on this node, across all queues without places of their own.</summary>
    public int MaxConcurrency { get; set; } = 10;

    /// <summary>
    /// How often an idle node looks for due messages nobody told it of. A worker that is the only one, on a host that is not set
    /// up for several nodes (<c>Elarion:SeveralNodes</c>), asks PostgreSQL only when a message comes due, and every 30 seconds
    /// all the same (ADR-0322); the interval is then how late it may start one that was due later.
    /// </summary>
    public TimeSpan PollingInterval { get; set; } = TimeSpan.FromSeconds(1);

    /// <summary>
    /// How long the only worker goes without a look while nothing is due and nobody tells it anything (ADR-0322). Not a setting:
    /// it bounds what a lost wake-up costs, and only the tests need another value.
    /// </summary>
    internal TimeSpan LongestRest { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Whether a message this node cannot start at once wakes the workers of the other nodes, on PostgreSQL. Without it they
    /// find it at their next poll.
    /// </summary>
    public bool WakeOtherNodes { get; set; } = true;

    /// <summary>How long the messages of a node that stopped renewing stay with it.</summary>
    public TimeSpan LeaseDuration { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>How long a stopping node lets its running handlers go on before it cancels them.</summary>
    public TimeSpan ShutdownGrace { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>How long a message waits after its failed attempt, by the number of that attempt.</summary>
    public Func<int, TimeSpan> RetryDelay { get; set; } =
        static attempt => TimeSpan.FromSeconds(Math.Min(Math.Pow(2, attempt), 600) * (0.8 + Random.Shared.NextDouble() * 0.4));

    /// <summary>The limits, the priority and the weight of single queues, by name.</summary>
    public Dictionary<string, QueueOptions> ByName { get; } = new(StringComparer.Ordinal);

    internal void ReadFrom(IConfiguration section) {
        RunWorker = Read(section, nameof(RunWorker), "true or false", static text => bool.TryParse(text, out var value) ? value : (bool?)null)
                    ?? RunWorker;
        MaxConcurrency = ReadWhole(section, nameof(MaxConcurrency), 1) ?? MaxConcurrency;
        PollingInterval = ReadSpan(section, nameof(PollingInterval)) ?? PollingInterval;
        WakeOtherNodes = Read(section, nameof(WakeOtherNodes), "true or false",
            static text => bool.TryParse(text, out var value) ? value : (bool?)null) ?? WakeOtherNodes;
        LeaseDuration = ReadSpan(section, nameof(LeaseDuration)) ?? LeaseDuration;
        ShutdownGrace = ReadSpan(section, nameof(ShutdownGrace)) ?? ShutdownGrace;
        foreach (var child in section.GetSection(nameof(ByName)).GetChildren()) {
            var queue = ByName.TryGetValue(child.Key, out var known) ? known : new QueueOptions();
            queue.PerNode = ReadWhole(child, nameof(QueueOptions.PerNode), 0) ?? queue.PerNode;
            queue.AcrossNodes = ReadWhole(child, nameof(QueueOptions.AcrossNodes), 1) ?? queue.AcrossNodes;
            queue.Priority = ReadWhole(child, nameof(QueueOptions.Priority), int.MinValue) ?? queue.Priority;
            queue.Weight = Read(child, nameof(QueueOptions.Weight), QueueOptions.WeightRule,
                static text => int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value)
                               && QueueOptions.IsWeight(value) ? value : (int?)null) ?? queue.Weight;
            ByName[child.Key] = queue;
        }
    }

    private static int? ReadWhole(IConfiguration section, string key, int minimum) {
        return Read(section, key, minimum == int.MinValue ? "a whole number" : $"a whole number from {minimum}",
            text => int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) && value >= minimum
                ? value
                : (int?)null);
    }

    private static TimeSpan? ReadSpan(IConfiguration section, string key) {
        return Read(section, key, "a positive time span (\"00:00:05\")",
            static text => TimeSpan.TryParse(text, CultureInfo.InvariantCulture, out var value) && value > TimeSpan.Zero
                ? value
                : (TimeSpan?)null);
    }

    private static T? Read<T>(IConfiguration section, string key, string rule, Func<string, T?> parse) where T : struct {
        var text = section[key];
        if (string.IsNullOrWhiteSpace(text)) return null;

        return parse(text) ?? throw new InvalidOperationException(
            $"The configuration value '{(section as IConfigurationSection)?.Path ?? SectionName}:{key}' must be {rule}.");
    }
}

/// <summary>The limits, the priority and the weight of one queue.</summary>
public sealed class QueueOptions {
    /// <summary>
    /// How many calls of the queue run at once on one node; <see langword="null"/> for no limit of its own, <c>0</c> to keep
    /// the node out of the queue.
    /// </summary>
    public int? PerNode { get; set; }

    /// <summary>
    /// How many calls of the queue run at once across all nodes; <see langword="null"/> for no limit. The nodes then claim
    /// from the queue one after the other.
    /// </summary>
    public int? AcrossNodes { get; set; }

    /// <summary>
    /// A queue of a higher priority is served first; 0 unless set. The order is strict: a lower queue waits as long as a
    /// higher one has messages this node may start. To keep a share for it, give the higher one a <see cref="PerNode"/>
    /// limit below <see cref="QueuesOptions.MaxConcurrency"/>. A running message is never stopped for another one.
    /// </summary>
    public int Priority { get; set; }

    /// <summary>
    /// The queue's share among the queues of its priority, from 1 to 1000; 1 unless set. While several have due messages,
    /// the node starts their calls in proportion to their weights. A weight shares starts and not time, and a queue
    /// without messages saves nothing up.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is below 1 or above 1000.</exception>
    public int Weight {
        get;
        set => field = IsWeight(value)
            ? value
            : throw new ArgumentOutOfRangeException(nameof(value), value, $"The {nameof(Weight)} of a queue must be {WeightRule}.");
    } = DefaultWeight;

    internal const int DefaultWeight = 1;

    internal const string WeightRule = "a whole number from 1 to 1000. To serve the queue only when the others have no "
                                       + "messages, give it a lower Priority; to run none of its messages on a node, set PerNode to 0 there, "
                                       + "and to run none at all, pause the queue";

    internal static bool IsWeight(int value) {
        return value is >= 1 and <= 1000;
    }
}

internal sealed class QueuesOptionsChangeTokenSource(IConfiguration section) : IOptionsChangeTokenSource<QueuesOptions> {
    public string Name => Options.DefaultName;

    public IChangeToken GetChangeToken() {
        return section.GetReloadToken();
    }
}
