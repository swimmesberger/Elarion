using System.ComponentModel;
using Elarion.Abstractions.Hosting;
using Elarion.Migrations;
using Microsoft.Extensions.DependencyInjection;

namespace Elarion.Sql.Tenancy;

/// <summary>
/// What the composition entry's <c>UsePostgreSqlTenantStores</c> and <c>UseSqliteTenantStores</c> share (ADR-0152,
/// ADR-0160): the tenant catalog named as the host's database, and the start checks of a store per tenant.
/// </summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public static class TenantStoreComposition {
    /// <summary>
    /// Names <paramref name="kind"/>'s tenant catalog as the host's database, with <paramref name="connectionString"/>
    /// (<see langword="null"/> while missing), and adds the start check that refuses a store per tenant without the
    /// migration plan, which makes and migrates every tenant's store and tells which position a store must stand at.
    /// </summary>
    /// <returns>The connection string, <see langword="null"/> when it is missing or blank.</returns>
    public static string? UseTenantCatalog(IElarionBuilder elarion, ElarionDatabaseKind kind, string? connectionString) {
        var named = string.IsNullOrWhiteSpace(connectionString) ? null : connectionString;
        elarion.UseDatabase(new ElarionDatabase { Kind = kind, ConnectionString = named, IsTenantCatalog = true });
        elarion.CheckAtStart(static provider =>
            provider.GetService<IServiceProviderIsService>() is { } services
            && !services.IsService(typeof(MigrationRunnerFactory))
                ? "The host keeps a store per tenant without a migration plan, which makes and migrates every " +
                  "tenant's store: call AddElarionMigrations."
                : null);
        return named;
    }
}
