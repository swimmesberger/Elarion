using Microsoft.Extensions.Logging;

namespace Elarion.Sql.Tenancy;

/// <summary>
/// The loop across tenants (ADR-0160): the active tenants as the catalog lists them now, a scope inside each, a few at a
/// time, one result per tenant. A tenant whose work throws gets its exception as its result; the others go on.
/// </summary>
internal sealed class TenantLoop(IServiceProvider services, ITenantCatalog catalog, ILogger<TenantLoop>? logger)
    : ITenantLoop {
    /// <inheritdoc />
    public async Task<IReadOnlyList<TenantRunResult>> ForEachTenantAsync(
        Func<IServiceProvider, CancellationToken, Task> work, TenantLoopOptions? options = null,
        CancellationToken cancellationToken = default) {
        ArgumentNullException.ThrowIfNull(work);
        var concurrency = options?.MaxConcurrency ?? new TenantLoopOptions().MaxConcurrency;
        ArgumentOutOfRangeException.ThrowIfLessThan(concurrency, 1, nameof(options));

        var tenants = await catalog.ListAsync(TenantState.Active, cancellationToken).ConfigureAwait(false);
        var results = new TenantRunResult[tenants.Count];
        await Parallel.ForEachAsync(
            Enumerable.Range(0, tenants.Count),
            new ParallelOptions { MaxDegreeOfParallelism = concurrency, CancellationToken = cancellationToken },
            async (index, token) => {
                var tenantId = tenants[index].TenantId;
                try {
                    await using var scope = TenantScopedServices.CreateScope(services, tenantId);
                    await work(scope.ServiceProvider, token).ConfigureAwait(false);
                    results[index] = new TenantRunResult { TenantId = tenantId };
                }
                catch (Exception ex) when (!token.IsCancellationRequested) {
                    logger?.LogWarning(ex, "The work across tenants failed for tenant {TenantId}.", tenantId);
                    results[index] = new TenantRunResult { TenantId = tenantId, Error = ex };
                }
            }).ConfigureAwait(false);
        return results;
    }
}
