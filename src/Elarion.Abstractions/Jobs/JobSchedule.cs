namespace Elarion.Abstractions.Jobs;

/// <summary>
/// The schedule of a job as the build read it from <see cref="ScheduleAttribute"/> (spec 0069): the values as declared,
/// placeholders included, which the job store resolves while the application runs, and the generated code that creates
/// the command the schedule enqueues.
/// </summary>
/// <remarks>
/// Part of a <see cref="JobDescriptor"/>, emitted by the handler generator; a test may build one to schedule a handler of
/// its own.
/// </remarks>
public sealed record JobSchedule {
    /// <summary>The cron expression, or a placeholder; <see langword="null"/> for a schedule by <see cref="Every"/>.</summary>
    public string? Cron { get; init; }

    /// <summary>The time zone of <see cref="Cron"/>, or a placeholder; <see langword="null"/> for UTC.</summary>
    public string? TimeZone { get; init; }

    /// <summary>The interval, or a placeholder; <see langword="null"/> for a schedule by <see cref="Cron"/>.</summary>
    public string? Every { get; init; }

    /// <summary>Whether the schedule enqueues: a boolean or a placeholder; <see langword="null"/> for always.</summary>
    public string? Enabled { get; init; }

    /// <summary>Creates the command the schedule enqueues: the job's command, created without a value.</summary>
    public required Func<object> CreateCommand { get; init; }
}
