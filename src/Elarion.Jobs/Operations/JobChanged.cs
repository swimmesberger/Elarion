using Elarion.Abstractions;
using Elarion.Abstractions.Authorization;
using Elarion.Abstractions.ClientEvents;
using Elarion.Abstractions.Jobs;

namespace Elarion.Jobs.Operations;

/// <summary>
/// The client event <c>jobs.changed</c> (spec 0082, FR-028): a job changed its state or stored a progress report. A page
/// that shows the job reads it again, or takes what the event carries; a page that lists jobs reads its list again.
/// </summary>
/// <remarks>
/// <para>
/// <b>Who receives it.</b> The topic is per tenant and requires the permission of <c>jobs.get</c> (FR-042): a subscriber in
/// a tenant receives the changes of that tenant's jobs, a subscriber in no tenant those of every job <c>jobs.get</c> answers
/// it: in a store that several tenants share, every job; under a store per tenant, the jobs of the application's own
/// store. In a host with tenants that takes the permission <see cref="JobsModule.AllTenants"/>: a subscriber in no tenant without it is
/// told nothing.
/// </para>
/// <para>
/// <b>What it carries.</b> The job's id, name, queue, state, attempts, progress, end time and whether it is postponed;
/// never its key, its last error, its stored command or its saved state, which the application writes and which may hold
/// personal data (FR-029, FR-043).
/// </para>
/// <para>
/// <b>Read again.</b> Each node keeps the last change of each job for a quarter of a second and sends one event per job.
/// When more than 50 jobs of one tenant, or of no tenant, changed in that time it sends one event with
/// <see cref="ReadAgain"/> set and no job instead (FR-044). Like every client event it is a hint that may be lost: a
/// subscriber reads again when it reconnects.
/// </para>
/// </remarks>
[ClientEvent("jobs.changed")]
[PerTenant(AllTenantsPermission = JobsModule.AllTenants)]
[RequirePermission("jobs", "get")]
public sealed record JobChanged : IClientEvent {
    /// <summary>The job's id; <see langword="null"/> on an event that tells to read again.</summary>
    public Guid? Id { get; init; }

    /// <summary>The job's name as it is stored; <see langword="null"/> on an event that tells to read again.</summary>
    public string? Name { get; init; }

    /// <summary>The queue the job waits or ran in; <see langword="null"/> on an event that tells to read again.</summary>
    public string? Queue { get; init; }

    /// <summary>Where the job stands now; <see langword="null"/> on an event that tells to read again.</summary>
    public JobState? State { get; init; }

    /// <summary>How often a worker started it; <see langword="null"/> on an event that tells to read again.</summary>
    public int? Attempts { get; init; }

    /// <summary>Its latest progress report, or <see langword="null"/>.</summary>
    public JobProgress? Progress { get; init; }

    /// <summary>When it ended, or <see langword="null"/> while it waits or runs.</summary>
    public DateTimeOffset? EndedAt { get; init; }

    /// <summary>
    /// Whether the job waits because its handler postponed it (<see cref="AppError.RetryAfter"/>, spec 0092), rather than
    /// for its first attempt or a retry after a failure; <see langword="null"/> on an event that tells to read again. The
    /// reason is in what <c>jobs.get</c> answers.
    /// </summary>
    public bool? Postponed { get; init; }

    /// <summary>
    /// Whether more jobs changed than one event each would tell (FR-044): the event names no job, and a subscriber reads
    /// again what it shows.
    /// </summary>
    public bool ReadAgain { get; init; }
}
