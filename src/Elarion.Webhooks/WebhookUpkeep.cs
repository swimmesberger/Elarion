using Elarion.Abstractions.MultiTenancy;
using Elarion.Queues;
using Elarion.Sql;
using Elarion.StoreLoop;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Elarion.Webhooks;

/// <summary>
/// Deletes old events and deliveries (FR-025), what a deleted endpoint left (FR-024) and the secrets that sign no more, on every node that runs
/// messages and in every store it serves.
/// </summary>
internal sealed class WebhookUpkeep(
    IServiceScopeFactory scopes,
    WebhooksOptions options,
    IOptions<QueuesOptions> queues,
    TimeProvider time,
    ILogger<WebhookUpkeep> logger,
    IStoreLoop? stores = null) : BackgroundService {
    private const int Batch = 1000;
    private static readonly TimeSpan Interval = TimeSpan.FromHours(1);

    // Longer than a delivery that was sent again on its last day can wait.
    private static readonly TimeSpan WaitingLonger = TimeSpan.FromDays(7);

    // A publish that is not committed yet must not look like one of a deleted endpoint.
    private static readonly TimeSpan OrphanAfter = TimeSpan.FromHours(1);

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken) {
        if (!queues.Value.RunWorker) return;

        // Not all nodes of a rollout in the same minute.
        var wait = TimeSpan.FromMinutes(1 + Random.Shared.NextDouble() * 5);
        while (!stoppingToken.IsCancellationRequested) {
            // On the system's clock: the application's says what is old, not how long a node waits.
            await Task.Delay(wait, stoppingToken).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            if (stoppingToken.IsCancellationRequested) return;

            wait = Interval;
            try {
                await RunAsync(stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) {
                return;
            }
            catch (Exception ex) {
                // A database that is away for a moment must not end the upkeep.
                logger.LogError(ex, "The upkeep of the webhooks failed.");
            }
        }
    }

    /// <summary>One round, in every store.</summary>
    public Task RunAsync(CancellationToken ct) {
        return EveryStore.RunAsync(stores, scopes, RunAsync, logger, "The upkeep of the webhooks", ct);
    }

    private async Task RunAsync(IServiceScopeFactory store, CancellationToken ct) {
        var now = time.GetUtcNow();
        var before = now - TimeSpan.FromDays(options.KeepDays);
        await using (var scope = store.CreateAsyncScope())
            await scope.ServiceProvider.GetRequiredService<ISqlSession>().ExecuteAsync(
                    $"UPDATE {WebhookEndpointRow.Table} SET previous_secret = NULL, previous_until = NULL WHERE previous_until <= {now}", ct)
                .ConfigureAwait(false);

        await DeleteAsync(store, new SqlStatement(
            $"""
             DELETE FROM {WebhookDeliveryRow.Table} WHERE id IN (
                 SELECT d.id FROM {WebhookDeliveryRow.Table} d
                 WHERE d.created_at < {now - OrphanAfter} AND NOT EXISTS (SELECT 1 FROM {WebhookEndpointRow.Table} p WHERE p.id = d.endpoint_id)
                 LIMIT {Batch})
             """), ct).ConfigureAwait(false);
        await DeleteAsync(store, new SqlStatement(
            $"""
             DELETE FROM {WebhookDeliveryRow.Table} WHERE id IN (
                 SELECT id FROM {WebhookDeliveryRow.Table}
                 WHERE created_at < {before} AND (state <> 'Waiting' OR created_at < {before - WaitingLonger})
                 ORDER BY created_at LIMIT {Batch})
             """), ct).ConfigureAwait(false);
        await DeleteAsync(store, new SqlStatement(
            $"""
             DELETE FROM {WebhookEventRow.Table} WHERE id IN (
                 SELECT e.id FROM {WebhookEventRow.Table} e
                 WHERE e.created_at < {before} AND NOT EXISTS (SELECT 1 FROM {WebhookDeliveryRow.Table} d WHERE d.event_id = e.id)
                 ORDER BY e.created_at LIMIT {Batch})
             """), ct).ConfigureAwait(false);
    }

    // A thousand at a time, so that no publish waits for a long transaction.
    private static async Task DeleteAsync(IServiceScopeFactory store, SqlStatement statement, CancellationToken ct) {
        int deleted;
        do {
            await using var scope = store.CreateAsyncScope();
            deleted = await scope.ServiceProvider.GetRequiredService<ISqlSession>().ExecuteAsync(statement, ct).ConfigureAwait(false);
        } while (deleted == Batch);
    }
}
