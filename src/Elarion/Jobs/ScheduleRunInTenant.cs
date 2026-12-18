namespace Elarion.Jobs;

/// <summary>
/// Whether the current flow runs a schedule's job in a tenant's store (spec 0069, FR-023): the job store sets it around
/// the run, and the loop across tenants refuses to start inside it. The loop is a singleton that cannot see the scope's
/// <see cref="Abstractions.Jobs.IJobContext"/>, so the mark travels with the flow, as an application call's does.
/// </summary>
internal static class ScheduleRunInTenant {
    private static readonly AsyncLocal<string?> Current = new();

    /// <summary>The schedule whose job the flow runs in a tenant's store, or <see langword="null"/>.</summary>
    public static string? Schedule => Current.Value;

    /// <summary>Marks the flow until the returned value is disposed.</summary>
    /// <param name="schedule">The schedule's name.</param>
    public static IDisposable Enter(string schedule) {
        var previous = Current.Value;
        Current.Value = schedule;
        return new Exit(previous);
    }

    private sealed class Exit(string? previous) : IDisposable {
        public void Dispose() {
            Current.Value = previous;
        }
    }
}
