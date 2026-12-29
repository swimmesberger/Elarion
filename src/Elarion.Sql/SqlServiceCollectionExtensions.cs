using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using Elarion.Abstractions.Coordination;
using Elarion.Abstractions.Hosting;
using Elarion.Abstractions.MultiTenancy;
using Elarion.Abstractions.Pipeline;
using Elarion.Sql;
using Microsoft.Extensions.DependencyInjection.Extensions;

// A registration extension lives in the namespace of the type it extends (ADR-0189).
// ReSharper disable once CheckNamespace
namespace Microsoft.Extensions.DependencyInjection;

/// <summary>
/// Registers the database the SQL tier talks to, and with it the scoped SQL session that is the unit of work of every
/// request scope (ADR-0142). An <c>AddElarionSqlDatabase</c> overload registers the <see cref="ISqlDatabase"/>, the
/// single source of truth for which data source the tier uses, and the session over it: the scoped
/// <see cref="ISqlSession"/> a handler injects, the <see cref="ISqlSessionEnlistment"/> an EF Core context joins
/// through, and the <see cref="IUnitOfWork"/> the framework decorators commit, all one instance. A provider package's
/// <c>AddElarionPostgreSql</c> or <c>AddElarionSqlite</c> calls it for you.
/// </summary>
public static class SqlServiceCollectionExtensions {
    /// <summary>
    /// Registers the default <see cref="ISqlDatabase"/> over a <see cref="DbDataSource"/> already in the
    /// container — for a host that registered one idiomatically (Npgsql's <c>AddNpgsqlDataSource</c>). Use a
    /// <see cref="AddElarionSqlDatabase(IServiceCollection, Func{IServiceProvider, DbDataSource})">factory</see>
    /// overload instead to build and own the source here. Registers the scoped session over it as well.
    /// </summary>
    public static IServiceCollection AddElarionSqlDatabase(this IServiceCollection services) {
        ArgumentNullException.ThrowIfNull(services);

        services.TryAddSingleton<ISqlDatabase>(
            sp => new DataSourceSqlDatabase(
                sp.GetRequiredService<DbDataSource>(), sp.GetService<ISqlBatchDriver>()));
        // One database: it is also the catalog (ADR-0160).
        services.TryAddSingleton<ISqlCatalogDatabase>(
            sp => new DataSourceCatalogDatabase(
                sp.GetRequiredService<DbDataSource>(), sp.GetService<ISqlBatchDriver>()));

        return services.AddSession();
    }

    /// <summary>
    /// Registers the default <see cref="ISqlDatabase"/> over a <see cref="DbDataSource"/> built by
    /// <paramref name="dataSourceFactory"/> — the source is created and owned by the container (disposed on
    /// shutdown), so the host needs no separate <see cref="DbDataSource"/> registration. The common shape when
    /// the source needs services to configure it (a logger factory).
    /// </summary>
    public static IServiceCollection AddElarionSqlDatabase(
        this IServiceCollection services, Func<IServiceProvider, DbDataSource> dataSourceFactory) {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(dataSourceFactory);

        // Register the source as a container-created singleton so the container disposes it, then wrap it.
        services.TryAddSingleton<DbDataSource>(dataSourceFactory);
        return services.AddElarionSqlDatabase();
    }

    /// <summary>
    /// Registers a custom scoped <see cref="ISqlDatabase"/> — for per-request routing, where
    /// <see cref="ISqlDatabase.GetDataSource"/> reads the current tenant from <c>ICurrentUser</c>
    /// (or similar) and returns that tenant's or replica's pooled data source. Registers the scoped session over it
    /// as well.
    /// </summary>
    public static IServiceCollection AddElarionSqlDatabase<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TDatabase>(
        this IServiceCollection services)
        where TDatabase : class, ISqlDatabase {
        ArgumentNullException.ThrowIfNull(services);

        services.TryAddScoped<ISqlDatabase, TDatabase>();
        // The catalog is the database the scope routes to, unless the host keeps it apart (ADR-0160).
        services.TryAddScoped<ISqlCatalogDatabase>(sp => new RoutedCatalogDatabase(sp.GetRequiredService<ISqlDatabase>()));
        return services.AddSession();
    }

    /// <summary>
    /// Keeps the <b>catalog</b>, the store that belongs to no tenant, in a database of its own (ADR-0160): the
    /// <see cref="ISqlCatalogDatabase"/> hands out <paramref name="catalog"/>'s data source, and the scoped
    /// <see cref="ISqlCatalogSession"/> becomes a session of its own on it, beside the scope's <see cref="ISqlSession"/>.
    /// That session is not the unit of work: there is no transaction across two databases, so each of its statements
    /// commits on its own. Replaces the catalog registrations an <c>AddElarionSqlDatabase</c> overload made, in either
    /// order. A store per tenant (<c>Elarion.Sql.Tenancy</c>) calls it; a host with one database does not.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="catalog">The catalog's data source; the caller who registered it owns it.</param>
    /// <returns>The same service collection for chaining.</returns>
    public static IServiceCollection AddElarionSqlCatalogDatabase(
        this IServiceCollection services, Func<IServiceProvider, DbDataSource> catalog) {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(catalog);

        services.RemoveAll<ISqlCatalogDatabase>();
        services.RemoveAll<ISqlCatalogSession>();
        services.AddSingleton<ISqlCatalogDatabase>(sp => new DataSourceCatalogDatabase(
            catalog(sp), sp.GetService<ISqlBatchDriver>()));
        services.AddScoped<ISqlCatalogSession>(
            sp => new SqlSession(new CatalogAsDatabase(sp.GetRequiredService<ISqlCatalogDatabase>()),
                sp.GetService<ITenantContext>()));
        return services;
    }

    /// <summary>
    /// The scoped session over the registered <see cref="ISqlDatabase"/>: one instance per scope, resolved as the
    /// <see cref="ISqlSession"/>, the <see cref="ISqlSessionEnlistment"/>, the <see cref="IUnitOfWork"/> and, while the
    /// catalog is not kept apart, the <see cref="ISqlCatalogSession"/>. It
    /// replaces any unit of work registered before (the in-memory no-op that <c>AddElarionIdempotency</c> adds), and
    /// one registered after it with <c>TryAdd</c> does not replace it.
    /// </summary>
    private static IServiceCollection AddSession(this IServiceCollection services) {
        // Whether the database answers, for the host's health and its wait at the start (ADR-0272).
        services.TryAddSingleton<IDatabaseProbe, SqlDatabaseProbe>();
        // The session scopes tenant rows to the scope's ITenantContext, and sets the tenant for row-level security with
        // SqlTenantRowsSetting (ADR-0190).
        services.TryAddScoped(sp => new SqlSession(sp.GetRequiredService<ISqlDatabase>(), sp.GetService<ITenantContext>(),
            sp.GetService<SqlTenantRowsSetting>(), sp.GetService<INodeHints>()));
        services.TryAddScoped<ISqlSession>(sp => sp.GetRequiredService<SqlSession>());
        services.TryAddScoped<ISqlSessionEnlistment>(sp => sp.GetRequiredService<SqlSession>());
        services.TryAddScoped<ISqlCatalogSession>(sp => sp.GetRequiredService<SqlSession>());
        services.RemoveAll<IUnitOfWork>();
        services.AddScoped<IUnitOfWork>(sp => sp.GetRequiredService<SqlSession>());
        // What goes with a commit goes with this session's.
        services.RemoveAll<ICommitHints>();
        services.AddScoped<ICommitHints>(sp => sp.GetRequiredService<SqlSession>().CommitHints);
        return services;
    }
}
