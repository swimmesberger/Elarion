using System.Globalization;
using Microsoft.Extensions.Configuration;

namespace Elarion.Workflows;

/// <summary>How long the runs of workflows are kept after they ended (spec 0083).</summary>
/// <example>
/// <code>
/// "Elarion": { "Workflows": { "SucceededRetention": "7.00:00:00", "FailedRetention": "90.00:00:00" } }
/// </code>
/// </example>
public sealed class WorkflowsOptions {
    /// <summary>The section of the host's configuration.</summary>
    public const string SectionName = "Elarion:Workflows";

    /// <summary>How long a succeeded or cancelled run is kept with its steps.</summary>
    public TimeSpan SucceededRetention { get; set; } = TimeSpan.FromDays(7);

    /// <summary>How long a failed run is kept with its steps, for an operator to repair it.</summary>
    public TimeSpan FailedRetention { get; set; } = TimeSpan.FromDays(90);

    internal void ReadFrom(IConfiguration section) {
        SucceededRetention = Read(section, nameof(SucceededRetention)) ?? SucceededRetention;
        FailedRetention = Read(section, nameof(FailedRetention)) ?? FailedRetention;
    }

    private static TimeSpan? Read(IConfiguration section, string key) {
        var text = section[key];
        if (string.IsNullOrWhiteSpace(text)) return null;

        return TimeSpan.TryParse(text, CultureInfo.InvariantCulture, out var value) && value > TimeSpan.Zero
            ? value
            : throw new InvalidOperationException(
                $"The configuration value '{SectionName}:{key}' must be a positive time span (\"7.00:00:00\").");
    }
}
