using Elarion.Abstractions.Hosting;

namespace Elarion.Abstractions.Jobs;

/// <summary>
/// Lists, pauses, resumes and runs now the <see cref="ScheduleAttribute">schedules</see> of the application (spec 0069),
/// for an operator, without a deployment. Inject it into a handler or a service; it is scoped, like the store it reads.
/// </summary>
/// <remarks>
/// <para>
/// A schedule is named by its job's name; a former name of the job (<see cref="JobAttribute.Aliases"/>) finds it too, so
/// an operator's note or script that still holds the old name works. A pause is stored with the schedule: it holds on
/// every node, after a restart and across a deployment, also one that renames the job. A pause leaves a run that already
/// started, and a job that already waits, alone. Resuming does not catch up the times that passed during the pause.
/// </para>
/// <para>
/// Under a store per tenant each tenant's store has its schedules: a call inside a tenant reads and changes that tenant's.
/// </para>
/// </remarks>
/// <example>
/// <code>
/// await schedules.PauseAsync("invoices.flagOverdue", "The payment provider is down until Monday.", ct);
/// …
/// await schedules.ResumeAsync("invoices.flagOverdue", ct);
/// </code>
/// </example>
[UsesCapability(ElarionCapability.Jobs)]
public interface ISchedules {
    /// <summary>Every schedule of the composed modules, by name.</summary>
    /// <param name="ct">Cancels the read.</param>
    ValueTask<IReadOnlyList<ScheduleInfo>> ListAsync(CancellationToken ct = default);

    /// <summary>The schedule of the job <paramref name="name"/>, its current or a former name.</summary>
    /// <param name="name">The job's name.</param>
    /// <param name="ct">Cancels the read.</param>
    /// <returns>The schedule, or <see langword="null"/> when no composed job of the name has one.</returns>
    ValueTask<ScheduleInfo?> GetAsync(string name, CancellationToken ct = default);

    /// <summary>
    /// Stops the schedule from enqueueing its job on every node until <see cref="ResumeAsync"/>, with a note that says why.
    /// A run in progress goes on. Pausing a paused schedule replaces its note and keeps the time of its first pause, which
    /// is when its runs stopped (<see cref="ScheduleInfo.PausedAt"/>).
    /// </summary>
    /// <param name="name">The job's name, its current or a former one.</param>
    /// <param name="note">Why the schedule is paused, shown with it; <see langword="null"/> for none.</param>
    /// <param name="ct">Cancels the request.</param>
    /// <returns><see langword="false"/> when no composed job of the name has a schedule; nothing changed then.</returns>
    ValueTask<bool> PauseAsync(string name, string? note = null, CancellationToken ct = default);

    /// <summary>
    /// Lets a paused schedule enqueue its job again, from its next time on: the times that passed during the pause are not
    /// caught up. Resuming a schedule that is not paused changes nothing.
    /// </summary>
    /// <param name="name">The job's name, its current or a former one.</param>
    /// <param name="ct">Cancels the request.</param>
    /// <returns><see langword="false"/> when no composed job of the name has a schedule; nothing changed then.</returns>
    ValueTask<bool> ResumeAsync(string name, CancellationToken ct = default);

    /// <summary>
    /// Enqueues the schedule's job now, paused or not, as <see cref="IJobs"/> would, and leaves the schedule's times as
    /// they are. The run is no planned run: its <see cref="IJobContext.PlannedFor"/> is <see langword="null"/>.
    /// </summary>
    /// <param name="name">The job's name, its current or a former one.</param>
    /// <param name="ct">Cancels the enqueue.</param>
    /// <returns>What the enqueue did; <see langword="null"/> when no composed job of the name has a schedule.</returns>
    ValueTask<EnqueuedJob?> RunNowAsync(string name, CancellationToken ct = default);
}

/// <summary>A schedule, as <see cref="ISchedules"/> answers it.</summary>
public sealed record ScheduleInfo {
    /// <summary>The job's current name, which names the schedule.</summary>
    public required string Name { get; init; }

    /// <summary>The cron expression as configured now; <see langword="null"/> for a schedule by <see cref="Every"/>.</summary>
    public string? Cron { get; init; }

    /// <summary>The time zone of <see cref="Cron"/> as configured now; <see langword="null"/> for UTC or an interval.</summary>
    public string? TimeZone { get; init; }

    /// <summary>The interval as configured now; <see langword="null"/> for a schedule by <see cref="Cron"/>.</summary>
    public string? Every { get; init; }

    /// <summary>Whether the configuration lets the schedule enqueue its job.</summary>
    public required bool IsEnabled { get; init; }

    /// <summary>
    /// When the schedule next enqueues its job, by this node's definition; <see langword="null"/> while it is paused or
    /// switched off.
    /// </summary>
    public DateTimeOffset? NextAt { get; init; }

    /// <summary>
    /// The time up to which the schedule's times are handled: by an enqueue, by a waiting run that covered them, or by
    /// passing while the schedule was paused or switched off. <see langword="null"/> before the schedule was first seen.
    /// </summary>
    public DateTimeOffset? HandledUntil { get; init; }

    /// <summary>The job the schedule last enqueued; <see langword="null"/> before its first run.</summary>
    public Guid? LastJobId { get; init; }

    /// <summary>When the schedule was paused; <see langword="null"/> while it is not.</summary>
    public DateTimeOffset? PausedAt { get; init; }

    /// <summary>Why the schedule is paused, as the operator wrote it.</summary>
    public string? PauseNote { get; init; }

    /// <summary>Whether the schedule is paused.</summary>
    public bool IsPaused => PausedAt is not null;
}
