using Elarion.Abstractions.Coordination;
using Elarion.Abstractions.Scheduling;
using Elarion.Sql;
using Microsoft.Extensions.DependencyInjection;

namespace Elarion.Scheduling.PostgreSql;

/// <summary>
/// The PostgreSQL <see cref="IScheduledOccurrenceCoordinator"/>, written once against the SQL session (ADR-0145):
/// claims each recurring occurrence by inserting a <see cref="SchedulerClaimRow"/>, so exactly one node in a cluster
/// executes it (ADR-0025).
/// </summary>
/// <remarks>
/// An exact-slot claim (cron — wall-clock deterministic instants) is a plain <c>INSERT … ON CONFLICT DO NOTHING</c>
/// where the composite primary key serializes racers. A window claim (fixed-rate/fixed-delay — node-anchored instants)
/// is a conditional insert that succeeds only when no claim for the job exists within the dedupe window before the due
/// time; because two nodes inserting <i>different</i> instants would both pass a bare <c>NOT EXISTS</c> under read
/// committed, the window path first takes a per-job transactional advisory lock (<c>pg_advisory_xact_lock</c>), which
/// is cheap, self-releasing, and scoped to one job so unrelated jobs never contend. Each claim runs on a session of
/// its own, outside any request's unit of work.
/// </remarks>
internal sealed class PostgreSqlScheduledOccurrenceCoordinator(
    IServiceScopeFactory scopeFactory,
    TimeProvider timeProvider) : IScheduledOccurrenceCoordinator {
    /// <inheritdoc />
    public async ValueTask<bool> TryClaimAsync(ScheduledOccurrence occurrence, CancellationToken cancellationToken) {
        ArgumentException.ThrowIfNullOrWhiteSpace(occurrence.JobName, nameof(occurrence));

        // The catalog, resolved per claim: on a store per tenant a claim belongs to no tenant (ADR-0160).
        await using var scope = scopeFactory.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<ISqlCatalogDatabase>();
        await using var session = await database.OpenSessionAsync(cancellationToken).ConfigureAwait(false);

        var jobName = occurrence.JobName;
        var dueTime = occurrence.DueTimeUtc;
        var claimedAt = timeProvider.GetUtcNow();

        if (occurrence.DedupeWindow is not { } window) {
            // Exact slot: the primary key is the fence; one racer's insert affects a row, the others' affect none.
            var inserted = await session.ExecuteAsync(
                    $"""
                     INSERT INTO {SchedulerClaimRow.Table} (job_name, occurrence_utc, claimed_at_utc)
                     VALUES ({jobName}, {dueTime}, {claimedAt})
                     ON CONFLICT (job_name, occurrence_utc) DO NOTHING
                     """,
                    cancellationToken)
                .ConfigureAwait(false);
            return inserted == 1;
        }

        // Window claim: serialize claimants of this job with a transactional advisory lock, then insert only
        // if no claim exists within the window before the due time.
        var windowStart = dueTime - window;
        await using var transaction = await session.BeginTransactionAsync(cancellationToken: cancellationToken)
            .ConfigureAwait(false);

        var scopedKey = AdvisoryLockKey.FrameworkText(AdvisoryLockKey.Scopes.SchedulerJob, jobName);
        await session.ExecuteAsync($"SELECT pg_advisory_xact_lock(hashtextextended({scopedKey}, 0))", cancellationToken)
            .ConfigureAwait(false);
        // Rolling-upgrade bridge (ADR-0087): nodes of 0.2.21 and earlier lock the bare job name. Taking that key too,
        // always after the scoped one, keeps old and new nodes serialized while both run; no old node waits on the
        // scoped key, so the fixed order cannot deadlock. Remove once 0.2.21 is no longer a supported upgrade source.
        await session.ExecuteAsync($"SELECT pg_advisory_xact_lock(hashtextextended({jobName}, 0))", cancellationToken)
            .ConfigureAwait(false);

        var claimed = await session.ExecuteAsync(
                $"""
                 INSERT INTO {SchedulerClaimRow.Table} (job_name, occurrence_utc, claimed_at_utc)
                 SELECT {jobName}, {dueTime}, {claimedAt}
                 WHERE NOT EXISTS (
                     SELECT 1 FROM {SchedulerClaimRow.Table} WHERE job_name = {jobName} AND occurrence_utc > {windowStart})
                 ON CONFLICT (job_name, occurrence_utc) DO NOTHING
                 """,
                cancellationToken)
            .ConfigureAwait(false);

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return claimed == 1;
    }
}
