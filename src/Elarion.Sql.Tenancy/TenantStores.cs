using System.Data.Common;
using Elarion.Abstractions.MultiTenancy;
using Elarion.Migrations;
using Elarion.Sql.Tenancy.Migrations;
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

    // For the targets this opens.
    private IServiceProvider Root => services;
    private MigrationRunnerFactory Factory => factory;
    private ITenantStoreProvider Provider => provider;
    private TenantDataSources? DataSources => dataSources;
    private ILogger? Logger => logger;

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

    /// <inheritdoc />
    public async Task<IReadOnlyList<string>> ListTenantsAsync(CancellationToken cancellationToken) {
        if (SingleTenant is { } single) return [single];

        var tenants = await catalog.ListAsync(TenantState.Active, cancellationToken).ConfigureAwait(false);
        return [.. tenants.Select(tenant => tenant.TenantId)];
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<string>> ListInactiveTenantsAsync(CancellationToken cancellationToken) {
        if (SingleTenant is not null) return [];

        var tenants = await catalog.ListAsync(null, cancellationToken).ConfigureAwait(false);
        return [.. tenants.Where(static tenant => tenant.State is TenantState.Suspended or TenantState.Provisioning).Select(static tenant => tenant.TenantId)];
    }

    /// <inheritdoc />
    public async Task<TenantStoreTarget> OpenAsync(string tenantId, CancellationToken cancellationToken) {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);
        if (SingleTenant is { } single) {
            if (single != tenantId)
                throw new InvalidOperationException(
                    $"This host is the instance of tenant '{single}'; it has no store of tenant '{tenantId}'.");
            return new Target(this, tenantId, null);
        }

        var row = await catalog.GetAsync(tenantId, cancellationToken).ConfigureAwait(false);
        if (row.State == TenantState.Erased || row.Location is null)
            throw new InvalidOperationException($"Tenant '{tenantId}' is erased; it has no store.");

        return new Target(this, tenantId, row.Location);
    }

    /// <inheritdoc />
    public async Task DropStoresAsync(CancellationToken cancellationToken) {
        if (SingleTenant is not null || !await CatalogRecordsTenantsAsync(cancellationToken).ConfigureAwait(false))
            return;

        foreach (var row in await catalog.ReadAllAsync(cancellationToken).ConfigureAwait(false)) {
            if (row.Location is not { } store) continue;

            dataSources?.Evict(store);
            await provider.DropAsync(store, cancellationToken).ConfigureAwait(false);
            logger?.LogInformation("Dropped the store of tenant {TenantId}.", row.TenantId);
        }
    }

    // The catalog's table exists once the step that creates it ran; a catalog database that cannot be opened yet (the
    // first reset creates it) records no tenant either.
    private async Task<bool> CatalogRecordsTenantsAsync(CancellationToken cancellationToken) {
        var database = services.GetRequiredService<IMigrationDatabaseFactory>().Create(factory.Options, logger);
        IReadOnlyList<MigrationStepInfo> pending;
        try {
            pending = await factory.Create(database, MigrationStore.Catalog).GetPendingAsync(cancellationToken)
                .ConfigureAwait(false);
        }
        catch (DbException) {
            return false;
        }

        return !pending.Any(step => step.Stream == TenantCatalogMigrations.Stream.Name
                                    && step.Version == TenantCatalogTablesMigration.TablesVersion);
    }

    private async Task<(IReadOnlyList<TenantRunResult> Results, IReadOnlyList<MigrationStepResult> Steps)>
        MigrateActiveAsync(CancellationToken cancellationToken) {
        var tenants = await catalog.ListAsync(TenantState.Active, cancellationToken).ConfigureAwait(false);
        var steps = new List<MigrationStepResult>();
        var results = await TenantLoop.RunAsync(tenants, static tenant => tenant.TenantId,
            Math.Max(1, options.MigrationConcurrency),
            async (tenant, token) => {
                var applied = await MigrateStoreAsync(tenant.TenantId, tenant.Location, token).ConfigureAwait(false);
                lock (steps) steps.AddRange(applied);
            },
            (tenantId, ex) => logger?.LogError(ex, "The migration plan failed on the store of tenant {TenantId}.", tenantId),
            cancellationToken).ConfigureAwait(false);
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

    /// <summary>
    /// One tenant's store (ADR-0166), on a data source of its own: the runner's <c>MigrateAsync</c> is the stores' own,
    /// which records the position; its other members read the store through the target's database.
    /// </summary>
    private sealed class Target : TenantStoreTarget {
        private readonly TenantStores _stores;
        private readonly string? _location;
        private DbDataSource? _dataSource;
        private IMigrationRunner _runner = null!;
        private IMigrationDatabaseTools _tools = null!;

        public Target(TenantStores stores, string tenantId, string? location) : base(tenantId) {
            _stores = stores;
            _location = location;
            Services = new TenantScopedServices(stores.Root, tenantId, location);
            Open();
        }

        public override IMigrationRunner Runner => _runner;

        public override IServiceProvider Services { get; }

        public override IMigrationDatabaseTools Tools => _tools;

        public override async Task ResetAsync(CancellationToken cancellationToken) {
            if (_location is not { } store)
                throw new InvalidOperationException(
                    $"This host is the instance of tenant '{TenantId}': its store is the configured database; reset the " +
                    "host's database instead.");

            // The store goes with every connection to it, this target's included, which is opened again on the new one.
            await CloseAsync().ConfigureAwait(false);
            _stores.DataSources?.Evict(store);
            await _stores.Provider.DropAsync(store, cancellationToken).ConfigureAwait(false);
            await _stores.Provider.CreateAsync(store, cancellationToken).ConfigureAwait(false);
            Open();
        }

        public override ValueTask DisposeAsync() {
            return CloseAsync();
        }

        private void Open() {
            IMigrationDatabase database;
            if (_location is null) {
                database = _stores.Root.GetRequiredService<IMigrationDatabaseFactory>()
                    .Create(_stores.Factory.Options, _stores.Logger);
                _tools = _stores.Root.GetRequiredService<IMigrationDatabaseTools>();
            }
            else {
                _dataSource = _stores.Provider.CreateDataSource(_location);
                database = _stores.Provider.CreateMigrationDatabase(_dataSource, _stores.Factory.Options, _stores.Logger);
                _tools = _stores.Provider.CreateTools(_location, _dataSource);
            }

            _runner = new RecordingRunner(
                _stores.Factory.Create(database, MigrationStore.Tenant, Services),
                token => _stores.SingleTenant is null
                    ? _stores.MigrateStoreAsync(TenantId, _location, token)
                    : _stores.MigrateTenantStoresAsync(token));
        }

        private async ValueTask CloseAsync() {
            if (_dataSource is null) return;

            await _dataSource.DisposeAsync().ConfigureAwait(false);
            _dataSource = null;
        }
    }

    /// <summary>A runner whose <see cref="MigrateAsync"/> is the stores' migration of one store, which records its position.</summary>
    private sealed class RecordingRunner(
        IMigrationRunner store,
        Func<CancellationToken, Task<IReadOnlyList<MigrationStepResult>>> migrate) : IMigrationRunner {
        public Task<IReadOnlyList<MigrationStepResult>> MigrateAsync(CancellationToken cancellationToken = default) {
            return migrate(cancellationToken);
        }

        public Task<MigrationValidationResult> ValidateAsync(CancellationToken cancellationToken = default) {
            return store.ValidateAsync(cancellationToken);
        }

        public Task<IReadOnlyList<MigrationStepInfo>> GetPendingAsync(CancellationToken cancellationToken = default) {
            return store.GetPendingAsync(cancellationToken);
        }

        public Task BaselineAsync(string version, string? description = null, string? stream = null,
            CancellationToken cancellationToken = default) {
            return store.BaselineAsync(version, description, stream, cancellationToken);
        }

        public Task ResolveFailedAsync(string version, ResolveAction action, string? stream = null,
            CancellationToken cancellationToken = default) {
            return store.ResolveFailedAsync(version, action, stream, cancellationToken);
        }

        public Task<IReadOnlyList<MigrationStepResult>> RunRepeatableStepsAsync(
            CancellationToken cancellationToken = default) {
            return store.RunRepeatableStepsAsync(cancellationToken);
        }

        public IReadOnlyList<MigrationStreamInfo> DescribePlan() {
            return store.DescribePlan();
        }

        public Task<IReadOnlyList<MigrationHistoryLocation>> FindOrphanedStreamsAsync(
            CancellationToken cancellationToken = default) {
            return store.FindOrphanedStreamsAsync(cancellationToken);
        }

        public Task<bool> DropStreamAsync(string schema, CancellationToken cancellationToken = default) {
            return store.DropStreamAsync(schema, cancellationToken);
        }
    }
}
