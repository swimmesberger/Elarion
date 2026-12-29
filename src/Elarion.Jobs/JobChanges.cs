using Elarion.Abstractions.ClientEvents;
using Elarion.Abstractions.Jobs;
using Elarion.ClientEventFeeds;
using Elarion.Jobs.Operations;
using Elarion.Sql;
using Microsoft.Extensions.Logging;

namespace Elarion.Jobs;

/// <summary>
/// The columns of a job that its end needs beside those it writes: what its client event carries (spec 0082, FR-029,
/// FR-043), never the key, the last error, the command or the saved state, and who waits for it.
/// </summary>
[SqlRecord("elarion_jobs")]
internal sealed partial record JobChangeRow {
    [SqlKey]
    public required Guid Id { get; init; }

    public required string Name { get; init; }

    public required string Queue { get; init; }

    public required int Attempts { get; init; }

    public string? TenantId { get; init; }

    public Guid? ParentId { get; init; }

    public string? ParentResource { get; init; }

    public DateTimeOffset? PlannedFor { get; init; }

    public string? ScheduleName { get; init; }

    public int? ProgressPercent { get; init; }

    public string? ProgressText { get; init; }

    public DateTimeOffset? ProgressOnUtc { get; init; }

    public DateTimeOffset? EndedOnUtc { get; init; }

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
/// <param name="State">Its state.</param>
/// <param name="Attempts">How often a worker started it.</param>
/// <param name="Progress">Its latest progress report, or <see langword="null"/>.</param>
/// <param name="EndedAt">When it ended, or <see langword="null"/> while it waits or runs.</param>
/// <param name="Tenant">The tenant it is published for, or <see langword="null"/> for none.</param>
/// <param name="NoTenant">Whether it is published for the subscribers in no tenant as well.</param>
/// <param name="Postponed">Whether it waits because its handler postponed it (spec 0092).</param>
internal sealed record JobChange(
    Guid Id,
    string Name,
    string Queue,
    JobState State,
    int Attempts,
    JobProgressValue? Progress,
    DateTimeOffset? EndedAt,
    string? Tenant,
    bool NoTenant,
    bool Postponed = false) {
    /// <summary>A job that waits from now on, of the store <paramref name="storeKey"/>.</summary>
    public static JobChange Waiting(JobRow row, string storeKey) {
        var (tenant, noTenant) = Audience(storeKey, row.TenantId);
        return new JobChange(row.Id, row.Name, row.Queue, JobState.Waiting, row.Attempts, ProgressOf(row.ProgressPercent,
            row.ProgressText, row.ProgressOnUtc), null, tenant, noTenant);
    }

    /// <summary>The job of <paramref name="row"/> in the state it has now.</summary>
    public static JobChange Of(JobChangeRow row, JobState state, string storeKey) {
        var (tenant, noTenant) = Audience(storeKey, row.TenantId);
        return new JobChange(row.Id, row.Name, row.Queue, state, row.Attempts, ProgressOf(row.ProgressPercent,
            row.ProgressText, row.ProgressOnUtc), row.EndedOnUtc, tenant, noTenant);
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
            State = State,
            Attempts = Attempts,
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
}
