using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Elarion.Migrations;

/// <summary>
/// Builds runners of the application's migration plan over a database of the caller's choosing (ADR-0160): the plan
/// <c>AddElarionMigrations</c> configured, with every step source and stream registered, for one set of steps or both. A
/// store per tenant builds the catalog's runner and one runner per tenant store from it; a host with one database never
/// needs it, because its <see cref="IMigrationRunner"/> runs the whole plan. Registered by <c>AddElarionMigrations</c>.
/// </summary>
public sealed class MigrationRunnerFactory {
    private readonly IServiceProvider _services;

    internal MigrationRunnerFactory(MigrationOptions options, IServiceProvider services) {
        Options = options;
        _services = services;
    }

    /// <summary>The options <c>AddElarionMigrations</c> configured: the history table, the timeouts, the step sources.</summary>
    public MigrationOptions Options { get; }

    /// <summary>
    /// A runner of the plan over <paramref name="database"/>.
    /// </summary>
    /// <param name="database">The database to migrate.</param>
    /// <param name="store">The one set of steps to run; <see langword="null"/> runs both.</param>
    /// <param name="stepServices">
    /// The provider a step's scope comes from: for a tenant's store, one whose scopes are inside that tenant, so that a
    /// code step's <c>ISqlSession</c> is the tenant's. <see langword="null"/> takes the application's.
    /// </param>
    public IMigrationRunner Create(IMigrationDatabase database, MigrationStore? store = null,
        IServiceProvider? stepServices = null) {
        ArgumentNullException.ThrowIfNull(database);
        var logger = _services.GetService<ILogger<MigrationRunner>>();
        var codeMigrations = _services.GetServices<ICodeMigration>().ToList();
        var requiredData = _services.GetServices<IRequiredData>().ToList();
        var sources = _services.GetServices<IMigrationStepSource>().ToList();
        if (codeMigrations.Count > 0) sources.Add(new CodeMigrationStepSource(codeMigrations));
        if (requiredData.Count > 0) sources.Add(new RequiredDataStepSource(requiredData));

        return new MigrationRunner(database, Options, logger, stepServices ?? _services, sources,
            _services.GetServices<MigrationStream>(), store);
    }
}

/// <summary>
/// The tenant stores of a host that keeps a store per tenant (ADR-0160). When one is registered, the
/// <see cref="IMigrationRunner"/> of <c>AddElarionMigrations</c> runs the catalog's steps on the configured database,
/// which is the catalog, and then this, which runs the tenant's steps on every tenant store. <c>Elarion.Sql.Tenancy</c>
/// registers it.
/// </summary>
public interface ITenantStoreMigrator {
    /// <summary>
    /// Runs the tenant's steps of the plan on every tenant store, a few at a time, and records per tenant where it
    /// stands. Called after the catalog's steps ran.
    /// </summary>
    /// <returns>The steps recorded on every tenant store, in no particular order across tenants.</returns>
    /// <exception cref="MigrationException">The plan failed on at least one tenant store; the message names each.</exception>
    Task<IReadOnlyList<MigrationStepResult>> MigrateTenantStoresAsync(CancellationToken cancellationToken);

    /// <summary>The ids of the active tenants, the ones <see cref="MigrateTenantStoresAsync"/> migrates (ADR-0166).</summary>
    Task<IReadOnlyList<string>> ListTenantsAsync(CancellationToken cancellationToken);

    /// <summary>
    /// The ids of the tenants that have a store and are not active: suspended, or not provisioned to the end. Nothing migrates
    /// their stores, and what is in them is read again once they are active.
    /// </summary>
    Task<IReadOnlyList<string>> ListInactiveTenantsAsync(CancellationToken cancellationToken);

    /// <summary>
    /// One tenant's store, for the database commands and the test fixture to act on (ADR-0166): a runner of the tenant's
    /// steps there, services whose scopes are inside the tenant, the store's database tools. The caller disposes it.
    /// </summary>
    /// <exception cref="InvalidOperationException">The catalog knows no such tenant, or the tenant is erased.</exception>
    Task<TenantStoreTarget> OpenAsync(string tenantId, CancellationToken cancellationToken);

    /// <summary>
    /// Drops the store of every tenant the catalog records, whatever its state, and leaves the catalog as it is; the
    /// catalog is dropped next by whoever calls this (<c>db reset</c>). A catalog that was never migrated records none.
    /// </summary>
    Task DropStoresAsync(CancellationToken cancellationToken);
}

/// <summary>
/// One tenant's store, opened by <see cref="ITenantStoreMigrator.OpenAsync"/> (ADR-0166): what the database commands and
/// the test fixture need to act on that store and no other.
/// </summary>
public abstract class TenantStoreTarget : IAsyncDisposable {
    /// <summary>Creates the target of <paramref name="tenantId"/>.</summary>
    protected TenantStoreTarget(string tenantId) {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);
        TenantId = tenantId;
    }

    /// <summary>The tenant.</summary>
    public string TenantId { get; }

    /// <summary>
    /// A runner of the tenant's steps of the plan on the tenant's store. Its <see cref="IMigrationRunner.MigrateAsync"/>
    /// records in the catalog where the store now stands, as the host's migration does.
    /// </summary>
    public abstract IMigrationRunner Runner { get; }

    /// <summary>
    /// The application's services, whose scopes are inside the tenant, so that a scope's <c>ISqlSession</c> is the
    /// tenant's store even while the store is behind the plan.
    /// </summary>
    public abstract IServiceProvider Services { get; }

    /// <summary>The database tools on the tenant's store: describe it, empty its tables.</summary>
    public abstract IMigrationDatabaseTools Tools { get; }

    /// <summary>
    /// Drops the tenant's store and creates it again, empty; run <see cref="Runner"/> next. Refused on an instance per
    /// tenant, whose store is the configured database.
    /// </summary>
    public abstract Task ResetAsync(CancellationToken cancellationToken);

    /// <inheritdoc />
    public abstract ValueTask DisposeAsync();
}

/// <summary>
/// How a host that keeps a store per tenant puts itself back on one database (ADR-0160): the database commands that
/// migrate a throwaway database with the whole plan (<c>db snapshot</c>, <c>db dump</c>) apply it to their copy of the
/// application's services after the provider redirected them, so that both sets of steps, the catalog's and the
/// tenant's, run on that one database and a code step's session reaches it. Registered as an instance by the
/// registration that keeps the stores apart.
/// </summary>
/// <param name="apply">Changes the copied services to the shape of a host with one database.</param>
public sealed class OneDatabaseRegistration(Action<IServiceCollection> apply) {
    /// <summary>Changes <paramref name="services"/> to the shape of a host with one database.</summary>
    public void Apply(IServiceCollection services) {
        ArgumentNullException.ThrowIfNull(services);
        apply(services);
    }

    /// <summary>Applies every <see cref="OneDatabaseRegistration"/> registered in <paramref name="services"/>.</summary>
    internal static void ApplyAll(IServiceCollection services) {
        foreach (var registration in services
                     .Where(d => d.ServiceType == typeof(OneDatabaseRegistration) && d.ImplementationInstance is not null)
                     .Select(d => (OneDatabaseRegistration)d.ImplementationInstance!)
                     .ToList())
            registration.Apply(services);
    }
}

/// <summary>
/// The <see cref="IMigrationRunner"/> of a host with a store per tenant: everything on the catalog, and a
/// <see cref="MigrateAsync"/> that goes on to every tenant store.
/// </summary>
internal sealed class CatalogFirstMigrationRunner(
    MigrationRunner catalog,
    ITenantStoreMigrator tenants,
    Func<IReadOnlyList<MigrationStreamInfo>> describeWholePlan) : IMigrationRunner {
    /// <summary>The catalog's runner.</summary>
    public MigrationRunner Catalog => catalog;

    /// <summary>The tenant stores.</summary>
    public ITenantStoreMigrator Tenants => tenants;

    /// <summary>The whole plan, both sets of steps, as a schema snapshot records it.</summary>
    public IReadOnlyList<MigrationStreamInfo> DescribeWholePlan() {
        return describeWholePlan();
    }

    public async Task<IReadOnlyList<MigrationStepResult>> MigrateAsync(CancellationToken cancellationToken = default) {
        var applied = await catalog.MigrateAsync(cancellationToken);
        var tenantSteps = await tenants.MigrateTenantStoresAsync(cancellationToken);
        return [.. applied, .. tenantSteps];
    }

    public Task<MigrationValidationResult> ValidateAsync(CancellationToken cancellationToken = default) {
        return catalog.ValidateAsync(cancellationToken);
    }

    public Task<IReadOnlyList<MigrationStepInfo>> GetPendingAsync(CancellationToken cancellationToken = default) {
        return catalog.GetPendingAsync(cancellationToken);
    }

    public Task BaselineAsync(string version, string? description = null, string? stream = null,
        CancellationToken cancellationToken = default) {
        return catalog.BaselineAsync(version, description, stream, cancellationToken);
    }

    public Task ResolveFailedAsync(string version, ResolveAction action, string? stream = null,
        CancellationToken cancellationToken = default) {
        return catalog.ResolveFailedAsync(version, action, stream, cancellationToken);
    }

    public Task<IReadOnlyList<MigrationStepResult>> RunRepeatableStepsAsync(CancellationToken cancellationToken = default) {
        return catalog.RunRepeatableStepsAsync(cancellationToken);
    }

    public IReadOnlyList<MigrationStreamInfo> DescribePlan() {
        return catalog.DescribePlan();
    }

    // The catalog's database, like ValidateAsync; the database commands visit each tenant store with its own runner.
    public Task<IReadOnlyList<MigrationHistoryLocation>> FindOrphanedStreamsAsync(
        CancellationToken cancellationToken = default) {
        return catalog.FindOrphanedStreamsAsync(cancellationToken);
    }

    public Task<bool> DropStreamAsync(string schema, CancellationToken cancellationToken = default) {
        return catalog.DropStreamAsync(schema, cancellationToken);
    }
}
