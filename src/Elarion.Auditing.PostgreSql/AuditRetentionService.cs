using Elarion.Sql;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Elarion.Auditing.PostgreSql;

/// <summary>
/// Periodically deletes audit records older than the configured retention window. Registered only when the host
/// opts into retention (<see cref="AuditRetentionOptions.RetainFor"/>); the delete is one statement over the
/// <c>occurred_at_utc</c> index on a scope's session, idempotent and safe to run on every instance concurrently (the
/// redundancy trade-off documented for the idempotency purge, ADR-0021, applies unchanged).
/// </summary>
internal sealed class AuditRetentionService(
    IServiceScopeFactory scopeFactory,
    AuditRetentionOptions options,
    TimeProvider timeProvider,
    ILogger<AuditRetentionService> logger) : BackgroundService {
    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken) {
        if (options.RetainFor is not { } retainFor) return;

        using var timer = new PeriodicTimer(options.PollingInterval, timeProvider);

        while (!stoppingToken.IsCancellationRequested) {
            try {
                await PurgeAsync(retainFor, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) {
                break;
            }
            catch (Exception ex) {
                // A failed cycle (e.g. a transient database error) must not stop the worker; the next tick retries.
                logger.LogError(ex, "Audit-log retention purge failed.");
            }

            if (!await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false)) break;
        }
    }

    internal async Task<int> PurgeAsync(TimeSpan retainFor, CancellationToken ct) {
        await using var scope = scopeFactory.CreateAsyncScope();
        var session = scope.ServiceProvider.GetRequiredService<ISqlSession>();
        var cutoff = timeProvider.GetUtcNow() - retainFor;
        var purged = await session
            .ExecuteAsync($"DELETE FROM {AuditLogRow.Table} WHERE occurred_at_utc < {cutoff}", ct)
            .ConfigureAwait(false);
        if (purged > 0) logger.LogInformation("Audit-log retention purge deleted {Count} expired record(s).", purged);
        return purged;
    }
}
