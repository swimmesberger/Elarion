using Elarion.Abstractions.MultiTenancy;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Elarion.Auditing.PostgreSql;

/// <summary>
/// Seals the audit trail every <see cref="AuditSealOptions.Interval"/> (ADR-0229). Safe on every node: one seals, the
/// others find the lock taken and wait for their next tick.
/// </summary>
/// <remarks>
/// Under a store per tenant the audit trail lives in each tenant store (ADR-0160), and so does its chain of seals: the
/// worker seals in every tenant store the node serves through the loop across stores (<see cref="IStoreLoop"/>,
/// ADR-0164), and in the application's own store, where the calls in no tenant are recorded (spec 0164); on a host with
/// one database it seals once.
/// </remarks>
internal sealed class AuditSealService(
    IServiceScopeFactory scopeFactory,
    AuditSealer sealer,
    AuditSealOptions options,
    TimeProvider timeProvider,
    ILogger<AuditSealService> logger,
    IStoreLoop? stores = null,
    AuditOwnStoreTables? ownTables = null) : BackgroundService {
    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken) {
        using var timer = new PeriodicTimer(options.Interval, timeProvider);

        while (!stoppingToken.IsCancellationRequested) {
            try {
                await AuditStores.RunInEachAsync(stores, ownTables, scopeFactory,
                    async (scopes, ct) => await sealer.SealAsync(scopes, ct).ConfigureAwait(false),
                    logger, "Audit sealing", stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) {
                break;
            }
            catch (Exception ex) {
                // A failed cycle (a transient database error, a key service that does not answer) must not stop the
                // worker: the records stay unsealed and the next tick seals them.
                logger.LogError(ex, "Audit sealing failed; the records written since the last seal stay unsealed.");
            }

            if (!await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false)) break;
        }
    }
}
