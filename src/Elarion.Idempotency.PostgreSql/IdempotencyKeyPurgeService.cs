using Elarion.Abstractions.Idempotency;
using Elarion.Abstractions.MultiTenancy;
using Elarion.StoreLoop;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Elarion.Idempotency.PostgreSql;

/// <summary>
/// Periodically deletes expired (past-retention) completed idempotency records. Records are self-expiring — each
/// carries its handler's retention window — so the purge is a simple indexed delete of everything past due.
/// Mirrors the outbox delivery/retention worker.
/// </summary>
/// <remarks>
/// Under a store per tenant the keys live in each tenant store (ADR-0160), and the purge runs in every tenant store the
/// node serves through the loop across stores (<see cref="IStoreLoop"/>, ADR-0164); on a host with one database it runs
/// once.
/// </remarks>
internal sealed class IdempotencyKeyPurgeService(
    IServiceScopeFactory scopeFactory,
    IdempotencyPurgeOptions options,
    TimeProvider timeProvider,
    ILogger<IdempotencyKeyPurgeService> logger,
    IStoreLoop? stores = null) : BackgroundService {
    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken) {
        using var timer = new PeriodicTimer(options.PollingInterval, timeProvider);

        while (!stoppingToken.IsCancellationRequested) {
            try {
                await EveryStore.RunAsync(stores, scopeFactory, PurgeAsync, logger, "Idempotency-key retention purge",
                    stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) {
                break;
            }
            catch (Exception ex) {
                // A failed cycle (e.g. a transient database error) must not stop the worker; the next tick retries.
                logger.LogError(ex, "Idempotency-key retention purge failed.");
            }

            if (!await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false)) break;
        }
    }

    private async Task PurgeAsync(IServiceScopeFactory scopes, CancellationToken ct) {
        await using var scope = scopes.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<IIdempotencyStore>();
        var purged = await store.PurgeCompletedAsync(timeProvider.GetUtcNow(), ct).ConfigureAwait(false);
        if (purged > 0)
            logger.LogInformation("Idempotency-key retention purge deleted {Count} expired record(s).", purged);
    }
}
