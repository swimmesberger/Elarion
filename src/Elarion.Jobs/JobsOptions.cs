using System.Globalization;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;

namespace Elarion.Jobs;

/// <summary>
/// Configures how long ended jobs are kept (ADR-0221), from the section <c>Elarion:Jobs</c> of the host's configuration
/// and from code. How jobs run is configured on the queues they wait in: <c>Elarion:Queues</c>
/// (<c>Elarion.Queues.QueuesOptions</c>).
/// </summary>
/// <example>
/// <code>
/// "Elarion": {
///   "Queues": { "ByName": { "deploy": { "PerNode": 1, "AcrossNodes": 2 } } },
///   "Jobs": { "FailedRetention": "30.00:00:00" }
/// }
/// </code>
/// </example>
public sealed class JobsOptions {
    /// <summary>The configuration section the options are read from.</summary>
    public const string SectionName = "Elarion:Jobs";

    /// <summary>How long a job that succeeded, was cancelled or superseded is kept. Defaults to 7 days.</summary>
    public TimeSpan SucceededRetention { get; set; } = TimeSpan.FromDays(7);

    /// <summary>How long a job that failed or was interrupted is kept. Defaults to 90 days.</summary>
    public TimeSpan FailedRetention { get; set; } = TimeSpan.FromDays(90);

    /// <summary>Reads the values <paramref name="section"/> sets; a value it does not set keeps what code gave it.</summary>
    internal void ReadFrom(IConfiguration section) {
        SucceededRetention = ReadSpan(section, nameof(SucceededRetention), SucceededRetention);
        FailedRetention = ReadSpan(section, nameof(FailedRetention), FailedRetention);
    }

    private static TimeSpan ReadSpan(IConfiguration section, string key, TimeSpan fallback) {
        var value = section[key];
        if (string.IsNullOrWhiteSpace(value)) return fallback;

        return TimeSpan.TryParse(value, CultureInfo.InvariantCulture, out var parsed) && parsed > TimeSpan.Zero
            ? parsed
            : throw new InvalidOperationException(
                $"The configuration value '{SectionName}:{key}' must be a positive time span (\"00:00:05\").");
    }
}

/// <summary>The reload token of the configuration section, so the options monitor reads a changed limit.</summary>
internal sealed class JobsOptionsChangeTokenSource(IConfiguration section) : IOptionsChangeTokenSource<JobsOptions> {
    public string Name => Options.DefaultName;

    public IChangeToken GetChangeToken() {
        return section.GetReloadToken();
    }
}
