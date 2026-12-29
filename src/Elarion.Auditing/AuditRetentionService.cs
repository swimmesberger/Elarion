using Elarion.Abstractions.MultiTenancy;
using Elarion.Sql;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Elarion.Auditing.PostgreSql;

/// <summary>
/// Periodically deletes audit records older than the configured retention window. Registered only when the host
/// opts into retention (<see cref="AuditRetentionOptions.RetainFor"/>); the delete is one statement over the
/// <c>occurred_at_utc</c> index on a scope's session, idempotent and safe to run on every instance concurrently (the
/// redundancy trade-off documented for the idempotency purge, ADR-0021, applies unchanged). On a sealed trail
/// (ADR-0229) the sealer purges instead: the records of whole seals, with an entry in the chain that says so, so a
/// purge is not mistaken for a removal.
/// </summary>
/// <remarks>
/// Under a store per tenant the audit trail lives in each tenant store (ADR-0160), and the purge runs in every tenant
/// store the node serves through the loop across stores (<see cref="IStoreLoop"/>, ADR-0164), and in the application's
/// own store, where the calls in no tenant are recorded (spec 0164); on a host with one database it runs once.
/// </remarks>
internal sealed class AuditRetentionService(
    IServiceScopeFactory scopeFactory,
    AuditRetentionOptions options,
    TimeProvider timeProvider,
    ILogger<AuditRetentionService> logger,
    IStoreLoop? stores = null,
    AuditSealer? sealer = null,
    AuditOwnStoreTables? ownTables = null) : BackgroundService {
    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken) {
        if (options.RetainFor is not { } retainFor) return;

        using var timer = new PeriodicTimer(options.PollingInterval, timeProvider);

        while (!stoppingToken.IsCancellationRequested) {
            try {
                await AuditStores.RunInEachAsync(stores, ownTables, scopeFactory,
                    async (scopes, ct) => await PurgeAsync(scopes, retainFor, ct).ConfigureAwait(false),
                    logger, "Audit-log retention purge", stoppingToken).ConfigureAwait(false);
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

    /// <summary>Purges on the application's own scope: the one database's audit trail.</summary>
    internal Task<int> PurgeAsync(TimeSpan retainFor, CancellationToken ct) {
        return PurgeAsync(scopeFactory, retainFor, ct);
    }

    private async Task<int> PurgeAsync(IServiceScopeFactory scopes, TimeSpan retainFor, CancellationToken ct) {
        var cutoff = timeProvider.GetUtcNow() - retainFor;
        if (sealer is not null) return await sealer.PurgeAsync(scopes, cutoff, ct).ConfigureAwait(false);

        await using var scope = scopes.CreateAsyncScope();
        var (session, tables) = scope.ServiceProvider.GetRequiredService<AuditStores>().Current();
        var purged = await session
            .ExecuteAsync($"DELETE FROM {tables.Log} WHERE occurred_at_utc < {cutoff}", ct)
            .ConfigureAwait(false);
        if (purged > 0) logger.LogInformation("Audit-log retention purge deleted {Count} expired record(s).", purged);
        return purged;
    }
}
