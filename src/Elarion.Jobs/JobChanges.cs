using Elarion.Abstractions.ClientEvents;
using Elarion.Abstractions.Jobs;
using Elarion.ClientEventFeeds;
using Elarion.Jobs.Operations;
using Elarion.Sql;
using Microsoft.Extensions.Logging;

namespace Elarion.Jobs;

/// <summary>
/// The columns of a job that its client event carries (spec 0082, FR-029, FR-043): never the key, the last error, the
/// command or the saved state. A statement that changes jobs returns them when it has no row of the job in hand.
/// </summary>
[SqlRecord("elarion_jobs")]
internal sealed partial record JobChangeRow {
    [SqlKey]
    public required Guid Id { get; init; }

    public required string Name { get; init; }

    public required string Queue { get; init; }

    public required string State { get; init; }

    public required int Attempt { get; init; }

    public string? TenantId { get; init; }

    public int? ProgressPercent { get; init; }

    public string? ProgressText { get; init; }

    public DateTimeOffset? ProgressOnUtc { get; init; }

    public DateTimeOffset? EndedOnUtc { get; init; }

    public bool Postponed { get; init; }

    /// <summary>The columns, for a <c>SELECT</c> or a <c>RETURNING</c>.</summary>
    public static readonly SqlStatement Columns = SqlStatement.Verbatim(JobChangeRowSqlMapper.Columns.All);
}

/// <summary>
/// One change of a job as its client event tells it (spec 0082, FR-028): the job as it stands after the change, and who
/// may be told.
/// </summary>
/// <param name="Id">The job's id.</param>
/// <param name="Name">Its stored name.</param>
/// <param name="Queue">Its queue.</param>
/// <param name="State">Its state as the store writes it (<see cref="JobStates"/>).</param>
/// <param name="Attempt">How often a worker started it.</param>
/// <param name="Progress">Its latest progress report, or <see langword="null"/>.</param>
/// <param name="EndedAt">When it ended, or <see langword="null"/> while it waits or runs.</param>
/// <param name="Tenant">The tenant it is published for, or <see langword="null"/> for none.</param>
/// <param name="NoTenant">Whether it is published for the subscribers in no tenant as well.</param>
/// <param name="Postponed">Whether it waits because its handler postponed it (spec 0092).</param>
internal sealed record JobChange(
    Guid Id,
    string Name,
    string Queue,
    string State,
    int Attempt,
    JobProgressValue? Progress,
    DateTimeOffset? EndedAt,
    string? Tenant,
    bool NoTenant,
    bool Postponed = false) {
    /// <summary>The change <paramref name="row"/> stands for, of the store <paramref name="storeKey"/>.</summary>
    public static JobChange Of(JobRow row, string storeKey) {
        var (tenant, noTenant) = Audience(storeKey, row.TenantId);
        return new JobChange(row.Id, row.Name, row.Queue, row.State, row.Attempt, ProgressOf(row.ProgressPercent,
            row.ProgressText, row.ProgressOnUtc), row.EndedOnUtc, tenant, noTenant,
            row.Postponed && row.State == JobStates.Waiting);
    }

    /// <summary>The change <paramref name="row"/> stands for, of the store <paramref name="storeKey"/>.</summary>
    public static JobChange Of(JobChangeRow row, string storeKey) {
        var (tenant, noTenant) = Audience(storeKey, row.TenantId);
        return new JobChange(row.Id, row.Name, row.Queue, row.State, row.Attempt, ProgressOf(row.ProgressPercent,
            row.ProgressText, row.ProgressOnUtc), row.EndedOnUtc, tenant, noTenant,
            row.Postponed && row.State == JobStates.Waiting);
    }

    /// <summary>
    /// The change of a running <paramref name="job"/> whose attempt ended as <paramref name="state"/> at
    /// <paramref name="now"/>, as <see cref="JobRules.EndAsync"/> wrote it: a job that waits again under <c>Keep</c>,
    /// <c>Replace</c> or <c>Merge</c> takes the current name <paramref name="current"/>; a report the throttle held back
    /// (<paramref name="progress"/>) is the job's progress; <paramref name="postponed"/> says that the end postponed it.
    /// </summary>
    public static JobChange Ended(JobRow job, string state, string storeKey, DateTimeOffset now, string current,
        JobProgressValue? progress, bool postponed = false) {
        var waits = state == JobStates.Waiting;
        return Of(job, storeKey) with {
            Name = waits && job.SingleWaiting ? current : job.Name,
            State = state,
            EndedAt = waits ? null : now,
            Postponed = waits && postponed,
            Progress = progress ?? ProgressOf(job.ProgressPercent, job.ProgressText, job.ProgressOnUtc)
        };
    }

    /// <summary>
    /// Who is told of a job (FR-042): those who may read it with <c>jobs.get</c>. Under a store per tenant
    /// (<paramref name="storeKey"/> names it) the store's tenant only, since a caller in no tenant reads the application's
    /// own store there; in a store several tenants share the job's tenant and those in no tenant; a job without a
    /// tenant, or of the application's own store, those in no tenant.
    /// </summary>
    public static (string? Tenant, bool NoTenant) Audience(string storeKey, string? rowTenant) {
        if (storeKey.Length > 0) return (storeKey, false);

        return (string.IsNullOrEmpty(rowTenant) ? null : rowTenant, true);
    }

    /// <summary>The client event of the change.</summary>
    public JobChanged ToEvent() {
        return new JobChanged {
            Id = Id,
            Name = Name,
            Queue = Queue,
            State = JobStates.Parse(State),
            Attempts = Attempt,
            Progress = Progress is { } p
                ? new JobProgress { Percent = p.Percent, Text = p.Text, ReportedAt = p.ReportedAt }
                : null,
            EndedAt = EndedAt,
            Postponed = Postponed
        };
    }

    private static JobProgressValue? ProgressOf(int? percent, string? text, DateTimeOffset? reportedAt) {
        return reportedAt is { } at ? new JobProgressValue(percent, text, at) : null;
    }
}

/// <summary>
/// Publishes the changes of jobs as the client event <c>jobs.changed</c> (spec 0082, FR-028, FR-044, FR-045), on this
/// node, without ever making the caller wait: the last change of each job in a window of a quarter of a second, once per
/// audience, or one event that tells an audience of more than <see cref="MostJobs"/> changed jobs to read again
/// (<see cref="ClientEventFeed{TKey, TChange, TEvent}"/> says how). It is off when the host has no client events, or its
/// topics do not include <c>jobs.changed</c> (the Jobs module is switched off).
/// </summary>
internal sealed class JobChangeFeed(IServiceProvider services, TimeProvider time, ILogger<JobChangeFeed> logger)
    : ClientEventFeed<Guid, JobChange, JobChanged>(services, time, logger) {
    /// <summary>How long the feed keeps the last change of each job before it publishes: a quarter of a second.</summary>
    public static readonly TimeSpan Window = ClientEventFeedLimits.Window;

    /// <summary>How many jobs of one audience may change in a window before it is told to read again: 50.</summary>
    public const int MostJobs = ClientEventFeedLimits.MostChanges;

    /// <summary>How many changes the feed holds in all, over every audience.</summary>
    public const int MostHeld = ClientEventFeedLimits.MostHeld;

    /// <inheritdoc />
    protected override JobChanged ReadAgain { get; } = new() { ReadAgain = true };

    /// <inheritdoc />
    protected override Guid KeyOf(JobChange change) => change.Id;

    /// <inheritdoc />
    protected override (string? Tenant, bool NoTenant) AudienceOf(JobChange change) => (change.Tenant, change.NoTenant);

    /// <inheritdoc />
    protected override JobChanged ToEvent(JobChange change) => change.ToEvent();

    /// <summary>
    /// Hands <paramref name="change"/> to the feed of <paramref name="services"/> once the transaction of
    /// <paramref name="session"/> committed, or now outside one. A transaction that rolls back, also to a savepoint before
    /// the change, publishes nothing; so does one the store cannot follow.
    /// </summary>
    public static void AfterCommit(ISqlSession session, IServiceProvider services, JobChange change) {
        if (services.GetService(typeof(JobChangeFeed)) is not JobChangeFeed { IsActive: true } feed) return;

        if (session.CurrentTransaction is null) {
            feed.Changed(change);
            return;
        }

        if (services.GetService(typeof(ISqlSessionEnlistment)) is ISqlSessionEnlistment enlistment
            && services.GetService(typeof(JobsCommitted)) is JobsCommitted committed)
            committed.AddChange(enlistment, change);
    }
}
