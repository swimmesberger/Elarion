using Elarion.Sql;
using Elarion.Sql.Sqlite;
using Elarion.Sql.Tenancy;
using System.Data.Common;
using Elarion.Abstractions.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

// The composition entry's options live beside IHostApplicationBuilder, so they are in scope wherever the host composes.
// ReSharper disable once CheckNamespace
namespace Microsoft.Extensions.Hosting;

/// <summary>The SQLite database of the composition entry (ADR-0152).</summary>
public static class SqliteElarionBuilderExtensions {
    /// <summary>
    /// Names the host's database: SQLite, at <paramref name="connectionString"/>. Registers the data source and the
    /// scoped SQL session that is the unit of work of every request (ADR-0142). <see langword="null"/> is accepted so
    /// the host can be built without it; such a host refuses to start.
    /// </summary>
    /// <param name="elarion">The composition.</param>
    /// <param name="connectionString">The connection string.</param>
    /// <returns>The composition, for chaining.</returns>
    public static IElarionBuilder UseSqlite(this IElarionBuilder elarion, string? connectionString) {
        ArgumentNullException.ThrowIfNull(elarion);
        var named = string.IsNullOrWhiteSpace(connectionString) ? null : connectionString;
        elarion.UseDatabase(new ElarionDatabase { Kind = ElarionDatabaseKind.Sqlite, ConnectionString = named });
        if (named is not null) {
            elarion.Services.AddElarionSqlite(named);
            return elarion;
        }

        // Built, never connected: the start check names the missing connection string before anything resolves this.
        elarion.Services.TryAddSingleton<DbDataSource>(static _ => throw new InvalidOperationException(
            "The host names a SQLite database without a connection string."));
        elarion.Services.AddElarionSqlDatabase(static sp => sp.GetRequiredService<DbDataSource>());
        return elarion;
    }

    /// <summary>
    /// Names the host's database: SQLite with a store per tenant (ADR-0160). <paramref name="catalogConnectionString"/>
    /// is the tenant catalog, the file that belongs to no tenant; each tenant's store is a file of its own,
    /// <c>{directory}/{tenantId}.db</c>. The scope's SQL session is its tenant's store and the unit of work commits
    /// there; <c>ISqlCatalogSession</c> is the catalog. The host also calls <c>AddElarionMigrations</c>: the plan makes
    /// and migrates every tenant's store. <see langword="null"/> is accepted for either argument so the host can be built
    /// without it; such a host refuses to start, naming what is missing.
    /// </summary>
    /// <param name="elarion">The composition.</param>
    /// <param name="catalogConnectionString">The tenant catalog's connection string.</param>
    /// <param name="directory">The directory the tenants' files are kept in.</param>
    /// <param name="configure">
    /// Configures the stores: an instance's one tenant (<see cref="TenantStoreOptions.Tenant"/>), the migration
    /// concurrency, the timings.
    /// </param>
    /// <returns>The composition, for chaining.</returns>
    /// <example>
    /// <code>
    /// builder.Services.AddElarionMigrations();
    /// builder.AddElarion(elarion =&gt; elarion.UseSqliteTenantStores("Data Source=data/catalog.db", "data/tenants"));
    /// </code>
    /// </example>
    public static IElarionBuilder UseSqliteTenantStores(
        this IElarionBuilder elarion,
        string? catalogConnectionString,
        string? directory,
        Action<TenantStoreOptions>? configure = null) {
        ArgumentNullException.ThrowIfNull(elarion);
        var named = TenantStoreComposition.UseTenantCatalog(elarion, ElarionDatabaseKind.Sqlite, catalogConnectionString);
        var tenants = string.IsNullOrWhiteSpace(directory) ? null : directory;
        if (tenants is null)
            elarion.CheckAtStart(static _ => SqliteTenantStoreServiceCollectionExtensions.MissingDirectory);

        elarion.Services.AddTenantStores(named, tenants, configure);
        return elarion;
    }
}
