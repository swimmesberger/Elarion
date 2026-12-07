using Elarion.Abstractions.MultiTenancy;
using Elarion.StoreLoop;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Elarion.Blobs;

/// <summary>
/// Periodically reclaims expired staged-upload sessions — the analog of S3's "abort incomplete
/// multipart upload" lifecycle rule for resumable upload transports. Provider-neutral: it sweeps
/// whatever <see cref="IStagedUploadStore"/> is registered.
/// </summary>
/// <remarks>
/// <para>
/// Mirrors the blob garbage collector: a <see cref="PeriodicTimer"/> drives sweeps on their own DI
/// scope, a full batch keeps draining, and the delete is idempotent, so multiple instances coexist.
/// </para>
/// <para>
/// When the host registers a loop across stores (<see cref="IStoreLoop"/>, a store per tenant, ADR-0164), each sweep
/// runs in every tenant store the node serves, with scopes inside the tenant; otherwise it runs once.
/// </para>
/// </remarks>
public sealed class StagedUploadGarbageCollector(
    IServiceScopeFactory scopeFactory,
    StagedUploadGcOptions options,
    TimeProvider timeProvider,
    ILogger<StagedUploadGarbageCollector> logger,
    IStoreLoop? stores = null) : BackgroundService {
    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken) {
        using var timer = new PeriodicTimer(options.PollingInterval, timeProvider);

        while (!stoppingToken.IsCancellationRequested) {
            try {
                await EveryStore.RunAsync(stores, scopeFactory, DrainAsync, logger,
                    "Staged-upload garbage-collection sweep", stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) {
                break;
            }
            catch (Exception ex) {
                logger.LogError(ex, "Staged-upload garbage-collection sweep failed.");
            }

            if (!await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false)) break;
        }
    }

    // A full batch likely means more is expiring, so a store is swept again without waiting until a sweep comes back
    // short.
    private async Task DrainAsync(IServiceScopeFactory scopes, CancellationToken cancellationToken) {
        while (await SweepAsync(scopes, cancellationToken).ConfigureAwait(false) >= options.BatchSize)
            cancellationToken.ThrowIfCancellationRequested();
    }

    private async Task<int> SweepAsync(IServiceScopeFactory scopes, CancellationToken cancellationToken) {
        await using var scope = scopes.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<IStagedUploadStore>();
        var olderThan = timeProvider.GetUtcNow() - options.SafetyMargin;
        var deleted = await store
            .DeleteExpiredAsync(olderThan, options.BatchSize, cancellationToken)
            .ConfigureAwait(false);
        if (deleted > 0)
            logger.LogInformation("Staged-upload garbage collection deleted {Count} expired session(s).", deleted);

        return deleted;
    }
}
