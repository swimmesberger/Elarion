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
internal sealed class CatalogFirstMigrationRunner(MigrationRunner catalog, ITenantStoreMigrator tenants) : IMigrationRunner {
    /// <summary>The catalog's runner.</summary>
    public MigrationRunner Catalog => catalog;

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
}
