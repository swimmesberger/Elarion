using System.Data.Common;
using Elarion.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Elarion.Sql.Tenancy;

/// <summary>
/// The lifecycle of the tenants' stores (ADR-0160): provisioning, the tenant's steps of the plan, suspend, export and
/// erase, and the run of the plan on every tenant store after the catalog's. Each operation records its progress in the
/// catalog before it acts on a store, so that it can be called again after a failure, and tells this node's
/// <see cref="TenantDirectory"/> at once. On an instance for one tenant (<see cref="TenantStoreOptions.Tenant"/>) the
/// configured database is that tenant's store and the only one.
/// </summary>
internal sealed class TenantStores(
    IServiceProvider services,
    MigrationRunnerFactory factory,
    ITenantStoreProvider provider,
    SqlTenantCatalog catalog,
    TenantDirectory? directory,
    TenantDataSources? dataSources,
    TenantStoreOptions options,
    ILogger<TenantStores>? logger) : ITenantStores, ITenantStoreMigrator {
    private string? SingleTenant => options.Tenant;

    /// <inheritdoc />
    public async Task<TenantInfo> ProvisionAsync(string tenantId, string? displayName = null,
        CancellationToken cancellationToken = default) {
        TenantIds.Validate(tenantId);
        if (SingleTenant is { } single && single != tenantId)
            throw new InvalidOperationException(
                $"This host is the instance of tenant '{single}'; it cannot provision tenant '{tenantId}'. A host keeps " +
                "a store per tenant when TenantStoreOptions.Tenant is left unset.");

        var location = SingleTenant is null ? provider.Locate(tenantId) : null;
        var row = await catalog.AddProvisioningAsync(tenantId, location, displayName, cancellationToken)
            .ConfigureAwait(false);
        Remember(row);
        switch (row.State) {
            case TenantState.Active:
                return row.ToInfo();
            case TenantState.Suspended or TenantState.Erased:
                throw new InvalidOperationException(
                    $"Tenant '{tenantId}' is {row.State.ToString().ToLowerInvariant()}; an existing tenant is not " +
                    "provisioned again, and an erased tenant's id is never given out again.");
        }

        if (row.Location is { } store) await provider.CreateAsync(store, cancellationToken).ConfigureAwait(false);
        await MigrateStoreAsync(tenantId, row.Location, cancellationToken).ConfigureAwait(false);
        row = await catalog.ChangeStateAsync(tenantId, TenantState.Active, [TenantState.Provisioning], cancellationToken)
            .ConfigureAwait(false);
        Remember(row);
        logger?.LogInformation("Provisioned tenant {TenantId}.", tenantId);
        return row.ToInfo();
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<MigrationStepResult>> MigrateAsync(string tenantId,
        CancellationToken cancellationToken = default) {
        var row = await catalog.GetAsync(tenantId, cancellationToken).ConfigureAwait(false);
        if (row.State == TenantState.Erased)
            throw new InvalidOperationException($"Tenant '{tenantId}' is erased; it has no store to migrate.");

        return await MigrateStoreAsync(tenantId, row.Location, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<TenantRunResult>> MigrateAllAsync(CancellationToken cancellationToken = default) {
        var (results, _) = await MigrateActiveAsync(cancellationToken).ConfigureAwait(false);
        return results;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<MigrationStepResult>> MigrateTenantStoresAsync(CancellationToken cancellationToken) {
        if (SingleTenant is { } single) {
            // The instance's one tenant: its row is made on the first start, and its store is the configured database.
            var row = await catalog.AddProvisioningAsync(single, null, null, cancellationToken).ConfigureAwait(false);
            var applied = await MigrateStoreAsync(single, null, cancellationToken).ConfigureAwait(false);
            if (row.State == TenantState.Provisioning)
                await catalog.ChangeStateAsync(single, TenantState.Active, [TenantState.Provisioning], cancellationToken)
                    .ConfigureAwait(false);
            return applied;
        }

        var (results, steps) = await MigrateActiveAsync(cancellationToken).ConfigureAwait(false);
        var failed = results.Where(result => !result.Succeeded).ToList();
        if (failed.Count == 0) return steps;

        throw new MigrationException(
            $"The migration plan failed on the store of {failed.Count} of {results.Count} tenants; each stays behind and " +
            "is refused until the plan has run on it. Fix the cause and migrate again, or suspend the tenant to start " +
            "without it. " + string.Join(" ", failed.Select(result => $"{result.TenantId}: {result.Error!.Message}")),
            failed[0].Error!);
    }

    /// <inheritdoc />
    public async Task SuspendAsync(string tenantId, CancellationToken cancellationToken = default) {
        var row = await catalog.ChangeStateAsync(tenantId, TenantState.Suspended, [TenantState.Active], cancellationToken)
            .ConfigureAwait(false);
        Remember(row);
        if (row.Location is { } store) dataSources?.Evict(store);
        logger?.LogInformation("Suspended tenant {TenantId}.", tenantId);
    }

    /// <inheritdoc />
    public async Task ActivateAsync(string tenantId, CancellationToken cancellationToken = default) {
        var row = await catalog.GetAsync(tenantId, cancellationToken).ConfigureAwait(false);
        if (row.State == TenantState.Active) return;
        if (row.State != TenantState.Suspended)
            throw new InvalidOperationException(
                $"Tenant '{tenantId}' is {row.State.ToString().ToLowerInvariant()}; only a suspended tenant is activated " +
                "(a provisioning one is provisioned again).");

        await MigrateStoreAsync(tenantId, row.Location, cancellationToken).ConfigureAwait(false);
        row = await catalog.ChangeStateAsync(tenantId, TenantState.Active, [TenantState.Suspended], cancellationToken)
            .ConfigureAwait(false);
        Remember(row);
        logger?.LogInformation("Activated tenant {TenantId}.", tenantId);
    }

    /// <inheritdoc />
    public async Task ExportAsync(string tenantId, Stream destination, CancellationToken cancellationToken = default) {
        ArgumentNullException.ThrowIfNull(destination);
        var row = await catalog.GetAsync(tenantId, cancellationToken).ConfigureAwait(false);
        if (row.State == TenantState.Erased)
            throw new InvalidOperationException($"Tenant '{tenantId}' is erased; it has no store to export.");

        await provider.ExportAsync(row.Location, destination, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task EraseAsync(string tenantId, CancellationToken cancellationToken = default) {
        if (SingleTenant is { } single)
            throw new InvalidOperationException(
                $"This host is the instance of tenant '{single}': its store is the configured database, which the host " +
                "does not drop. Erase the tenant by removing the instance.");

        var row = await catalog.GetAsync(tenantId, cancellationToken).ConfigureAwait(false);
        if (row.State != TenantState.Erased) {
            // Erased first, so that no node serves the store while it goes; a failure below leaves an erased tenant
            // whose erasure the next call completes.
            row = await catalog.ChangeStateAsync(tenantId, TenantState.Erased,
                [TenantState.Provisioning, TenantState.Active, TenantState.Suspended], cancellationToken).ConfigureAwait(false);
            Remember(row);
        }

        if (row.Location is { } store) {
            dataSources?.Evict(store);
            await provider.DropAsync(store, cancellationToken).ConfigureAwait(false);
        }

        Remember(await catalog.ForgetAsync(tenantId, cancellationToken).ConfigureAwait(false));
        logger?.LogInformation("Erased tenant {TenantId}.", tenantId);
    }

    private async Task<(IReadOnlyList<TenantRunResult> Results, IReadOnlyList<MigrationStepResult> Steps)>
        MigrateActiveAsync(CancellationToken cancellationToken) {
        var tenants = await catalog.ListAsync(TenantState.Active, cancellationToken).ConfigureAwait(false);
        var results = new TenantRunResult[tenants.Count];
        var steps = new List<MigrationStepResult>();
        await Parallel.ForEachAsync(
            Enumerable.Range(0, tenants.Count),
            new ParallelOptions {
                MaxDegreeOfParallelism = Math.Max(1, options.MigrationConcurrency),
                CancellationToken = cancellationToken
            },
            async (index, token) => {
                var tenant = tenants[index];
                try {
                    var applied = await MigrateStoreAsync(tenant.TenantId, tenant.Location, token).ConfigureAwait(false);
                    lock (steps) steps.AddRange(applied);
                    results[index] = new TenantRunResult { TenantId = tenant.TenantId };
                }
                catch (Exception ex) when (!token.IsCancellationRequested) {
                    logger?.LogError(ex, "The migration plan failed on the store of tenant {TenantId}.", tenant.TenantId);
                    results[index] = new TenantRunResult { TenantId = tenant.TenantId, Error = ex };
                }
            }).ConfigureAwait(false);
        return (results, steps);
    }

    /// <summary>
    /// Runs the tenant's steps on the store at <paramref name="location"/> (the configured database when
    /// <see langword="null"/>), each step's scope inside the tenant, and records where the store now stands.
    /// </summary>
    private async Task<IReadOnlyList<MigrationStepResult>> MigrateStoreAsync(string tenantId, string? location,
        CancellationToken cancellationToken) {
        DbDataSource? dataSource = null;
        try {
            IMigrationDatabase database;
            if (location is null) {
                database = services.GetRequiredService<IMigrationDatabaseFactory>().Create(factory.Options, logger);
            }
            else {
                dataSource = provider.CreateDataSource(location);
                database = provider.CreateMigrationDatabase(dataSource, factory.Options, logger);
            }

            var runner = factory.Create(database, MigrationStore.Tenant,
                new TenantScopedServices(services, tenantId, location));
            var applied = await runner.MigrateAsync(cancellationToken).ConfigureAwait(false);
            var row = await catalog.RecordPositionAsync(tenantId, MigrationPosition.Of(runner.DescribePlan()),
                cancellationToken).ConfigureAwait(false);
            Remember(row);
            return applied;
        }
        finally {
            if (dataSource is not null) await dataSource.DisposeAsync().ConfigureAwait(false);
        }
    }

    private void Remember(TenantRow row) {
        directory?.Put(TenantEntry.Of(row));
    }
}
