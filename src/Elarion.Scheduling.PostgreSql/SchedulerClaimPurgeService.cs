using Elarion.Sql;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Elarion.Scheduling.PostgreSql;

/// <summary>
/// Deletes scheduler claim rows older than <see cref="SchedulerClaimsOptions.ClaimRetention"/> in bounded
/// batches, so the claims table stays an indexed probe regardless of how many occurrences have fired.
/// Lease-free: the set-based delete is idempotent, so concurrent purges on several nodes are harmless.
/// </summary>
internal sealed class SchedulerClaimPurgeService(
    IServiceScopeFactory scopeFactory,
    SchedulerClaimsOptions options,
    TimeProvider timeProvider,
    ILogger<SchedulerClaimPurgeService> logger) : BackgroundService {
    protected override async Task ExecuteAsync(CancellationToken stoppingToken) {
        using var timer = new PeriodicTimer(options.PurgeInterval, timeProvider);

        while (!stoppingToken.IsCancellationRequested) {
            try {
                await PurgeAsync(stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) {
                return;
            }
            catch (Exception exception) {
                logger.LogError(exception, "Scheduler claim retention purge failed.");
            }

            try {
                if (!await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false)) return;
            }
            catch (OperationCanceledException) {
                return;
            }
        }
    }

    internal async Task<int> PurgeAsync(CancellationToken cancellationToken) {
        var cutoff = timeProvider.GetUtcNow() - options.ClaimRetention;

        await using var scope = scopeFactory.CreateAsyncScope();
        // The catalog: on a store per tenant the claims belong to no tenant (ADR-0160).
        var session = scope.ServiceProvider.GetRequiredService<ISqlCatalogSession>();

        var deleted = await session.ExecuteAsync(
                $"""
                 DELETE FROM {SchedulerClaimRow.Table} WHERE (job_name, occurrence_utc) IN (
                     SELECT job_name, occurrence_utc FROM {SchedulerClaimRow.Table}
                     WHERE occurrence_utc < {cutoff}
                     ORDER BY occurrence_utc
                     LIMIT {options.PurgeBatchSize})
                 """,
                cancellationToken)
            .ConfigureAwait(false);

        if (deleted > 0) logger.LogDebug("Purged {Count} scheduler claim row(s) past retention.", deleted);
        return deleted;
    }
}
