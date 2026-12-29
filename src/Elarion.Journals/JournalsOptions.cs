using System.Globalization;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;

namespace Elarion.Journals;

/// <summary>
/// How a node runs the consumers of the journals (ADR-0275). The worker reads everything but <see cref="RunWorker"/> at every
/// look, so a change of the configuration applies without a restart.
/// </summary>
/// <example>
/// <code>
/// "Elarion": { "Journals": { "MaxConcurrency": 20, "ByName": { "orders": { "KeepDays": 365 } } } }
/// </code>
/// </example>
public sealed class JournalsOptions {
    /// <summary>The section of the host's configuration.</summary>
    public const string SectionName = "Elarion:Journals";

    /// <summary>Whether this node runs consumers; it can append either way.</summary>
    public bool RunWorker { get; set; } = true;

    /// <summary>How many calls of consumers run at once on this node.</summary>
    public int MaxConcurrency { get; set; } = 10;

    /// <summary>
    /// How often an idle node looks for entries nobody told it of. A worker that is the only one, on a host that is not set up for
    /// several nodes (<c>Elarion:SeveralNodes</c>), asks PostgreSQL when something was appended, and every 30 seconds all the same
    /// (ADR-0322); the interval is then how late it may go on after a hold.
    /// </summary>
    public TimeSpan PollingInterval { get; set; } = TimeSpan.FromSeconds(1);

    /// <summary>
    /// How long the only worker, or the only node's stream, goes without a look while nobody tells it of an entry (ADR-0322). Not a
    /// setting: it bounds what a lost wake-up costs, and only the tests need another value.
    /// </summary>
    internal TimeSpan LongestRest { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Whether an append wakes the workers of the other nodes, on PostgreSQL. Without it they find the entry at their next
    /// poll.
    /// </summary>
    public bool WakeOtherNodes { get; set; } = true;

    /// <summary>How long the consumers of a node that stopped renewing stay with it.</summary>
    public TimeSpan LeaseDuration { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>How long a stopping node lets its running handlers go on before it cancels them.</summary>
    public TimeSpan ShutdownGrace { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>
    /// How long a consumer waits after entries failed one after the other, starting at 1. A single entry waits by the delay of
    /// the queues.
    /// </summary>
    public Func<int, TimeSpan> RetryDelay { get; set; } =
        static failures => TimeSpan.FromSeconds(Math.Min(Math.Pow(2, failures), 600) * (0.8 + Random.Shared.NextDouble() * 0.4));

    /// <summary>What single journals have of their own, by name.</summary>
    public Dictionary<string, JournalOptions> ByName { get; } = new(StringComparer.Ordinal);

    internal void ReadFrom(IConfiguration section) {
        RunWorker = ReadBool(section, nameof(RunWorker)) ?? RunWorker;
        MaxConcurrency = ReadWhole(section, nameof(MaxConcurrency)) ?? MaxConcurrency;
        PollingInterval = ReadSpan(section, nameof(PollingInterval)) ?? PollingInterval;
        WakeOtherNodes = ReadBool(section, nameof(WakeOtherNodes)) ?? WakeOtherNodes;
        LeaseDuration = ReadSpan(section, nameof(LeaseDuration)) ?? LeaseDuration;
        ShutdownGrace = ReadSpan(section, nameof(ShutdownGrace)) ?? ShutdownGrace;
        foreach (var child in section.GetSection(nameof(ByName)).GetChildren()) {
            var journal = ByName.TryGetValue(child.Key, out var known) ? known : new JournalOptions();
            journal.KeepDays = ReadWhole(child, nameof(JournalOptions.KeepDays)) ?? journal.KeepDays;
            ByName[child.Key] = journal;
        }
    }

    private static bool? ReadBool(IConfiguration section, string key) {
        return Read(section, key, "true or false", static text => bool.TryParse(text, out var value) ? value : (bool?)null);
    }

    private static int? ReadWhole(IConfiguration section, string key) {
        return Read(section, key, "a whole number from 1",
            static text => int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) && value >= 1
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

/// <summary>What one journal has of its own.</summary>
public sealed class JournalOptions {
    /// <summary>How many days its entries are kept, instead of what its <c>[Journal]</c> says.</summary>
    public int? KeepDays { get; set; }
}

internal sealed class JournalsOptionsChangeTokenSource(IConfiguration section) : IOptionsChangeTokenSource<JournalsOptions> {
    public string Name => Options.DefaultName;

    public IChangeToken GetChangeToken() {
        return section.GetReloadToken();
    }
}
