using Elarion.Abstractions.MultiTenancy;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Elarion.StoreLoop;

/// <summary>
/// How a framework background worker runs one unit of its work in every store (ADR-0164), compiled into each package that
/// has such a worker: once, on the application's own scopes, when the host registers no <see cref="IStoreLoop"/> (one
/// database); in every tenant store the node serves when it does (a store per tenant).
/// </summary>
internal static class EveryStore {
    /// <summary>
    /// Runs <paramref name="work"/> in every store. On a host with one database it runs once with
    /// <paramref name="scopeFactory"/>, and an exception reaches the caller as it always did. Under a store per tenant it
    /// runs in each tenant store through <paramref name="stores"/>; a tenant's failure is logged with the tenant and does
    /// not stop the others or reach the caller.
    /// </summary>
    /// <param name="stores">The host's loop across stores, <see langword="null"/> on a host with one database.</param>
    /// <param name="scopeFactory">The application's scope factory.</param>
    /// <param name="work">The unit of work, given the store's scope factory.</param>
    /// <param name="logger">The worker's logger.</param>
    /// <param name="what">What failed, as the log names it ("Outbox delivery cycle").</param>
    /// <param name="cancellationToken">Stops the work.</param>
    public static async Task RunAsync(
        IStoreLoop? stores,
        IServiceScopeFactory scopeFactory,
        Func<IServiceScopeFactory, CancellationToken, Task> work,
        ILogger logger,
        string what,
        CancellationToken cancellationToken) {
        if (stores is null) {
            await work(scopeFactory, cancellationToken).ConfigureAwait(false);
            return;
        }

        var results = await stores.ForEachStoreAsync(work, cancellationToken).ConfigureAwait(false);
        foreach (var result in results)
            if (result.Error is { } error)
                logger.LogError(error, "{Work} failed in the store of tenant {TenantId}.", what, result.TenantId);
    }
}
