using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using Elarion.Abstractions.Pipeline;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Elarion.Sql;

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
            sp => new DataSourceSqlDatabase(sp.GetRequiredService<DbDataSource>()));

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
        return services.AddSession();
    }

    /// <summary>
    /// The scoped session over the registered <see cref="ISqlDatabase"/>: one instance per scope, resolved as the
    /// <see cref="ISqlSession"/>, the <see cref="ISqlSessionEnlistment"/> and the <see cref="IUnitOfWork"/>. It
    /// replaces any unit of work registered before (the in-memory no-op that <c>AddElarionIdempotency</c> adds), and
    /// one registered after it with <c>TryAdd</c> does not replace it.
    /// </summary>
    private static IServiceCollection AddSession(this IServiceCollection services) {
        services.TryAddScoped(sp => new SqlSession(sp.GetRequiredService<ISqlDatabase>()));
        services.TryAddScoped<ISqlSession>(sp => sp.GetRequiredService<SqlSession>());
        services.TryAddScoped<ISqlSessionEnlistment>(sp => sp.GetRequiredService<SqlSession>());
        services.RemoveAll<IUnitOfWork>();
        services.AddScoped<IUnitOfWork>(sp => sp.GetRequiredService<SqlSession>());
        return services;
    }
}
