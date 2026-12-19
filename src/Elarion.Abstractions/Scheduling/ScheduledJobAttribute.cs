using System.ComponentModel;

namespace Elarion.Abstractions.Scheduling;

/// <summary>
/// Removed (spec 0069): a use fails the build with the name of its replacements. Work the application does once, by the
/// clock, is a command handler with <c>[Job]</c> and <c>[Schedule]</c>; work every node repeats for itself is a method
/// with <see cref="NodeTimerAttribute"/>.
/// </summary>
/// <remarks>
/// Kept for one release so the old attribute finds this message instead of an unknown type. Nothing reads it and it
/// does nothing. The constructor and the members of a plain type stay, so a use reports this one error and not a second
/// one about an argument; the members whose types are gone (<c>Overlap</c>, <c>MisfirePolicy</c>, <c>Placement</c>) are
/// not kept.
/// </remarks>
[Obsolete(Message, error: true)]
[EditorBrowsable(EditorBrowsableState.Never)]
[AttributeUsage(AttributeTargets.Method, AllowMultiple = false, Inherited = false)]
public sealed class ScheduledJobAttribute : Attribute {
    private const string Message =
        "[ScheduledJob] is removed. Work the application does once, by the clock, is a command handler with [Job] and "
        + "[Schedule]: it runs on one node and survives a crash. Work every node repeats for itself, such as refreshing "
        + "what it holds in memory, is a method with [NodeTimer]. See "
        + "https://elarion.wimmesberger.dev/docs/concepts/background-work";

    /// <summary>Removed; see the type.</summary>
    /// <param name="name">The job's name.</param>
    public ScheduledJobAttribute(string name) {
        _ = name;
    }

    /// <summary>Removed; see the type.</summary>
    public string? FixedRate { get; init; }

    /// <summary>Removed; see the type.</summary>
    public string? FixedDelay { get; init; }

    /// <summary>Removed; see the type.</summary>
    public string? Cron { get; init; }

    /// <summary>Removed; see the type.</summary>
    public string? TimeZone { get; init; }

    /// <summary>Removed; see the type.</summary>
    public string? InitialDelay { get; init; }

    /// <summary>Removed; see the type.</summary>
    public bool RunOnStart { get; init; }

    /// <summary>Removed; see the type.</summary>
    public string? Group { get; init; }

    /// <summary>Removed; see the type.</summary>
    public int MaxConcurrentRuns { get; init; }

    /// <summary>Removed; see the type.</summary>
    public string? Enabled { get; init; }
}
