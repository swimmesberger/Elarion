using Elarion.Abstractions.Hosting;
using Elarion.Migrations;
using Elarion.Sql.Tenancy;
using Microsoft.Extensions.DependencyInjection;

// The composition entry's options live beside IHostApplicationBuilder, so they are in scope wherever the host composes.
// ReSharper disable once CheckNamespace
namespace Microsoft.Extensions.Hosting;

/// <summary>The store per tenant of the composition entry (ADR-0152, ADR-0327).</summary>
public static class TenancyElarionBuilderExtensions {
    /// <summary>
    /// Names the host's database: a store per tenant (ADR-0160), kept where <paramref name="source"/> says. Use it instead of
    /// <c>UsePostgreSql</c> or <c>UseSqlite</c>. The source's database is the tenant catalog, which belongs to no tenant. The
    /// scope's SQL session is its tenant's store and the unit of work commits there; <c>ISqlCatalogSession</c> is the catalog.
    /// Every referenced package whose store belongs to a tenant (the jobs, idempotency, the audit trail) registers it on the
    /// tenant's store; the stores that belong to no tenant (role leases, app passwords, device identity) open the catalog. The
    /// host also calls <c>AddElarionMigrations</c>: the plan makes and migrates every tenant's store. Nothing opens a
    /// connection before the first request.
    /// </summary>
    /// <param name="elarion">The composition.</param>
    /// <param name="source">
    /// The database: <c>PostgreSqlTenantStores.On(connectionString)</c> or <c>SqliteTenantStores.In(catalog, directory)</c>.
    /// One without its connection string is accepted, so that a host whose connection string is injected at run time can be
    /// built without it (the schema export builds the host and never connects); such a host refuses to start.
    /// </param>
    /// <param name="configure">
    /// Configures the stores: an instance's one tenant (<see cref="TenantStoreOptions.Tenant"/>), the migration concurrency,
    /// the timings.
    /// </param>
    /// <returns>The composition, for chaining.</returns>
    /// <example>
    /// <code>
    /// builder.Services.AddElarionMigrations();
    /// builder.AddElarion(elarion =&gt; elarion.UseTenantStores(
    ///     PostgreSqlTenantStores.On(builder.Configuration.GetConnectionString("app"))));
    /// </code>
    /// </example>
    public static IElarionBuilder UseTenantStores(
        this IElarionBuilder elarion,
        TenantStoreSource source,
        Action<TenantStoreOptions>? configure = null) {
        ArgumentNullException.ThrowIfNull(elarion);
        ArgumentNullException.ThrowIfNull(source);
        elarion.UseDatabase(new ElarionDatabase {
            Kind = source.Kind, ConnectionString = source.CatalogConnectionString, IsTenantCatalog = true
        });
        // The plan makes and migrates every tenant's store and tells which position a store must stand at.
        elarion.CheckAtStart(static provider =>
            provider.GetService<IServiceProviderIsService>() is { } services
            && !services.IsService(typeof(MigrationRunnerFactory))
                ? "The host keeps a store per tenant without a migration plan, which makes and migrates every " +
                  "tenant's store: call AddElarionMigrations."
                : null);
        elarion.CheckAtStart(source.StartGap);
        elarion.Services.AddTenantStores(source, configure);
        return elarion;
    }
}
