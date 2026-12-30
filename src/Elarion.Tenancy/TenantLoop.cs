using Elarion.Abstractions.Jobs;
using Elarion.Abstractions.MultiTenancy;
using Elarion.Abstractions.Stores;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Elarion.Sql.Tenancy;

/// <summary>
/// The loop across tenants (ADR-0160): the active tenants as the catalog lists them now, a scope inside each, a few at a
/// time, one result per tenant. A tenant whose work throws gets its exception as its result; the others go on.
/// </summary>
/// <remarks>
/// Scoped: the scope it is resolved from says whether a schedule's job runs in it (spec 0069, FR-023). Each tenant's
/// scope is a new scope of the application, beside that one, not inside it.
/// </remarks>
internal sealed class TenantLoop(
    IServiceProvider services,
    ITenantCatalog catalog,
    IJobContext? job,
    ILogger<TenantLoop>? logger) : ITenantLoop {
    /// <inheritdoc />
    public async Task<IReadOnlyList<TenantRunResult>> ForEachTenantAsync(
        Func<IServiceProvider, CancellationToken, Task> work, TenantLoopOptions? options = null,
        CancellationToken cancellationToken = default) {
        ArgumentNullException.ThrowIfNull(work);
        // Spec 0069, FR-023: a schedule's job already runs in every tenant's store, inside the tenant; a job across tenants
        // runs in the application's own store and is not marked (spec 0070, FR-008).
        if (job?.ScheduledInEveryStore is { } schedule)
            throw new InvalidOperationException(
                $"The loop across tenants cannot run inside the job '{schedule}': its schedule already runs the job in "
                + "every tenant's store, inside the tenant, so the loop would visit every tenant once per tenant. Do the "
                + "work of the tenant the job runs in, or mark the job [OwnStore] so that it runs once, in no "
                + "tenant, where the loop works.");

        var concurrency = options?.MaxConcurrency ?? new TenantLoopOptions().MaxConcurrency;
        ArgumentOutOfRangeException.ThrowIfLessThan(concurrency, 1, nameof(options));

        var tenants = await catalog.ListAsync(TenantState.Active, cancellationToken).ConfigureAwait(false);
        return await RunAsync(tenants, static tenant => tenant.TenantId, concurrency,
            async (tenant, token) => {
                await using var scope = TenantScopedServices.CreateScope(services, tenant.TenantId);
                await work(scope.ServiceProvider, token).ConfigureAwait(false);
            },
            (tenantId, ex) => logger?.LogWarning(ex, "The work across tenants failed for tenant {TenantId}.", tenantId),
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// What every loop over tenants shares (the loop across tenants, the loop across stores, the migration plan): runs
    /// <paramref name="work"/> for each of <paramref name="tenants"/>, <paramref name="concurrency"/> at a time, and gives
    /// each tenant a result. A failure is that tenant's result and is reported to <paramref name="failed"/>; the others go
    /// on. A cancellation stops the loop and throws.
    /// </summary>
    public static async Task<IReadOnlyList<TenantRunResult>> RunAsync<T>(
        IReadOnlyList<T> tenants, Func<T, string> idOf, int concurrency, Func<T, CancellationToken, Task> work,
        Action<string, Exception>? failed, CancellationToken cancellationToken) {
        var results = new TenantRunResult[tenants.Count];
        await Parallel.ForEachAsync(
            Enumerable.Range(0, tenants.Count),
            new ParallelOptions { MaxDegreeOfParallelism = concurrency, CancellationToken = cancellationToken },
            async (index, token) => {
                var tenant = tenants[index];
                var tenantId = idOf(tenant);
                try {
                    await work(tenant, token).ConfigureAwait(false);
                    results[index] = new TenantRunResult { TenantId = tenantId };
                }
                catch (Exception ex) when (!token.IsCancellationRequested) {
                    failed?.Invoke(tenantId, ex);
                    results[index] = new TenantRunResult { TenantId = tenantId, Error = ex };
                }
            }).ConfigureAwait(false);
        return results;
    }
}

/// <summary>
/// The loop across stores of a store per tenant (ADR-0164): the framework's background work runs once in every tenant
/// store this node serves, <see cref="TenantStoreOptions.BackgroundConcurrency"/> at a time, with a scope factory whose
/// scopes are inside the tenant. The tenants come from the node's copy of the catalog, not from a catalog read, because
/// a worker may ask as often as every second; a tenant this node does not serve (not active, or its store
/// behind this node's plan) is left out, as a request for it would be refused.
/// </summary>
internal sealed class TenantStoreLoop(
    IServiceProvider services,
    TenantDirectory directory,
    TenantPlan plan,
    TenantStoreOptions options) : IStoreLoop {
    /// <inheritdoc />
    public IServiceScopeFactory OwnStore { get; } = new CatalogScopes(services);

    /// <inheritdoc />
    public IServiceScopeFactory Store(string key) {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        return new TenantScopedServices(services, key, null);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<StoreRunResult>> ForEachStoreAsync(
        Func<IServiceScopeFactory, CancellationToken, Task> work,
        CancellationToken cancellationToken = default) {
        ArgumentNullException.ThrowIfNull(work);
        var required = plan.Required;
        var served = directory.List()
            .Where(entry => entry.State == TenantState.Active && entry.Position.Covers(required))
            .Select(static entry => entry.TenantId)
            .ToList();
        // The worker that asked logs each failure, with what failed; the loop adds nothing to it.
        var results = await TenantLoop.RunAsync(served, static tenantId => tenantId, options.BackgroundConcurrency,
            (tenantId, token) => work(new TenantScopedServices(services, tenantId, null), token),
            null, cancellationToken).ConfigureAwait(false);
        return [.. results.Select(static result => new StoreRunResult { Store = result.TenantId, Error = result.Error })];
    }
}
