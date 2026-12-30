using Elarion.Abstractions.Hosting;
using Microsoft.Extensions.DependencyInjection;

namespace Elarion.Sql.Tenancy;

/// <summary>
/// Which database keeps the tenants' stores (ADR-0327): the tenant catalog, and the provider that makes a store beside it.
/// The database package gives one (<c>PostgreSqlTenantStores.On</c>, <c>SqliteTenantStores.In</c>), and
/// <c>UseTenantStores</c> or <c>AddElarionTenantStores</c> of <c>Elarion.Tenancy</c> takes it. This is all a database package
/// knows of tenants, so a host without that package has no tenant store.
/// </summary>
public abstract class TenantStoreSource {
    /// <summary>The kind of the catalog's database, and of every tenant's store.</summary>
    public abstract ElarionDatabaseKind Kind { get; }

    /// <summary>
    /// The catalog's connection string; <see langword="null"/> while it is missing, for a host that is built and never
    /// connected (the schema export). <c>AddElarionTenantStores</c> refuses such a source, and a composed host does not start.
    /// </summary>
    public abstract string? CatalogConnectionString { get; }

    /// <summary>Registers the catalog's database, as a host without tenant stores registers its one database.</summary>
    /// <param name="services">The host's services.</param>
    public abstract void AddCatalog(IServiceCollection services);

    /// <summary>The provider that makes, opens and drops the tenants' stores.</summary>
    /// <param name="services">The host's root provider.</param>
    public abstract ITenantStoreProvider CreateProvider(IServiceProvider services);

    /// <summary>
    /// What stops the host at start, in one sentence, or <see langword="null"/>. A missing
    /// <see cref="CatalogConnectionString"/> is not its to name.
    /// </summary>
    /// <param name="services">The built services; the check touches no infrastructure.</param>
    public virtual string? StartGap(IServiceProvider services) {
        return null;
    }
}
