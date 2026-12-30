using System.Data.Common;
using Elarion.Abstractions.Dispatch;
using Elarion.Abstractions.Jobs;
using Elarion.Abstractions.MultiTenancy;
using Elarion.Abstractions.Serialization;
using Elarion.Abstractions.Stores;
using Elarion.Migrations;
using Elarion.MultiTenancy;
using Elarion.Sql.Stores;
using Elarion.Sql.Tenancy.Migrations;
using Elarion.Sql.Tenancy.Operations;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

namespace Elarion.Sql.Tenancy;

/// <summary>Registers a store per tenant (ADR-0160).</summary>
public static class TenantStoreServiceCollectionExtensions {
    /// <summary>
    /// Keeps a store per tenant in the database <paramref name="source"/> names, which becomes the tenant catalog. Use it
    /// instead of <c>AddElarionPostgreSql</c> or <c>AddElarionSqlite</c>: the scope's <see cref="ISqlSession"/> is its tenant's
    /// store and refused without a tenant; the <see cref="ISqlOwnStoreSession"/> is the catalog; the migration plan runs the
    /// catalog's steps there and then the tenant's on every active tenant's store.
    /// </summary>
    /// <remarks>
    /// It registers the catalog's database, the tenant context (<see cref="ITenantContext"/>), whose resolver decides each
    /// request's tenant, <see cref="ITenantCatalog"/>, <see cref="ITenantStores"/>, <see cref="ITenantLoop"/> and
    /// <see cref="ITenantJobs"/>, and the loop across stores (<see cref="IStoreLoop"/>) through which
    /// the framework's background workers reach every tenant store (ADR-0164). A host with the composition entry calls
    /// <c>UseTenantStores</c> instead, which also checks the host at start.
    /// </remarks>
    /// <param name="services">The service collection, with no database registered.</param>
    /// <param name="source">
    /// The database: <c>PostgreSqlTenantStores.On(connectionString)</c> or <c>SqliteTenantStores.In(catalog, directory)</c>.
    /// </param>
    /// <param name="configure">Configures the stores: the migration concurrency, the timings.</param>
    /// <returns>The service collection.</returns>
    /// <exception cref="ArgumentException">The source has no connection string.</exception>
    public static IServiceCollection AddElarionTenantStores(
        this IServiceCollection services,
        TenantStoreSource source,
        Action<TenantStoreOptions>? configure = null) {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(source);
        if (source.CatalogConnectionString is null)
            throw new ArgumentException("The tenant catalog has no connection string.", nameof(source));

        return services.AddTenantStores(source, configure);
    }

    /// <summary>
    /// The registration behind <see cref="AddElarionTenantStores"/> and <c>UseTenantStores</c>, which accepts a source without
    /// its connection string: the host is then built and never connected, and its start check refuses to start it.
    /// </summary>
    internal static IServiceCollection AddTenantStores(
        this IServiceCollection services,
        TenantStoreSource source,
        Action<TenantStoreOptions>? configure) {
        if (services.Any(descriptor => descriptor.ServiceType == typeof(TenantStoreOptions)))
            throw new InvalidOperationException("A store per tenant is registered once.");

        var options = new TenantStoreOptions();
        configure?.Invoke(options);
        ArgumentOutOfRangeException.ThrowIfLessThan(options.MigrationConcurrency, 1, nameof(options.MigrationConcurrency));
        ArgumentOutOfRangeException.ThrowIfLessThan(options.BackgroundConcurrency, 1,
            nameof(options.BackgroundConcurrency));
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(options.CatalogRefreshInterval, TimeSpan.Zero,
            nameof(options.CatalogRefreshInterval));
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(options.PoolIdleTimeout, TimeSpan.Zero,
            nameof(options.PoolIdleTimeout));

        ArgumentException.ThrowIfNullOrWhiteSpace(options.TenantClaim, nameof(options.TenantClaim));

        // What the operations of the Tenants module record with.
        services.AddElarionAuditing();
        services.AddSingleton(new StoreClaim(options.TenantClaim));
        services.AddSingleton<ChosenTenant>();
        services.TryAddScoped<ITenantResolver, ClaimsTenantResolver>();
        services.TryAddScoped<WholeApplicationCaller>();
        services.TryAddScoped<ITenantContext>(static sp => new TenantContext(
            sp.GetRequiredService<ITenantResolver>(), sp.GetRequiredService<WholeApplicationCaller>()));
        services.TryAddScoped<IScopeStore, TenantScopeStore>();
        // A tenant resolved for one principal is dropped when the scope is seeded with another one.
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IDispatchScopeInitializer, TenantScopeInitializer>());
        source.AddCatalog(services);
        services.AddSingleton(options);
        services.TryAddSingleton(TimeProvider.System);
        StoreDatabase.AddStream(services, TenantCatalogMigrations.Stream);
        services.AddCodeMigration<TenantCatalogTablesMigration>();
        services.AddCodeMigration<StoreNamesMigration>();

        services.AddSingleton<ITenantStoreProvider>(source.CreateProvider);
        services.AddSingleton(sp => new SqlTenantCatalog(
            sp.GetRequiredService<ISqlOwnStoreDatabase>(), sp.GetRequiredService<TimeProvider>()));
        services.AddSingleton<ITenantCatalog>(sp => sp.GetRequiredService<SqlTenantCatalog>());
        services.AddSingleton(sp => new TenantStores(
            sp,
            sp.GetRequiredService<MigrationRunnerFactory>(),
            sp.GetRequiredService<ITenantStoreProvider>(),
            sp.GetRequiredService<SqlTenantCatalog>(),
            sp.GetRequiredService<TenantDirectory>(),
            sp.GetRequiredService<TenantDataSources>(),
            options,
            sp.GetService<ILogger<TenantStores>>()));
        services.AddSingleton<ITenantStores>(sp => sp.GetRequiredService<TenantStores>());
        services.AddSingleton<IStoreMigrator>(sp => sp.GetRequiredService<TenantStores>());
        // Scoped: the loop asks the scope whether a schedule's job runs in a tenant's store (spec 0069, FR-023).
        services.AddScoped<ITenantLoop>(sp => new TenantLoop(
            sp, sp.GetRequiredService<ITenantCatalog>(),
            sp.GetService<IJobContext>(), sp.GetService<ILogger<TenantLoop>>()));
        // Scoped: the hand-out asks the scope which job runs (spec 0070, FR-013). The job context and the JSON options come
        // with the jobs; a host without them is refused when it calls.
        services.TryAddSingleton(static sp => new TenantJobDescriptors(
            sp.GetServices<JobDescriptor>(), sp.GetServices<IJobDescriptorSource>()));
        services.AddScoped<ITenantJobs>(sp => new TenantJobs(
            sp, sp.GetRequiredService<ITenantCatalog>(), sp.GetService<IJobContext>(), sp.GetRequiredService<TenantJobDescriptors>(),
            sp.GetService<IElarionJsonSerialization>(), sp.GetService<ILogger<TenantJobs>>()));

        services.AddSingleton(sp => new TenantDirectory(
            sp.GetRequiredService<DbDataSource>(), options, sp.GetRequiredService<TimeProvider>(),
            sp.GetService<ILogger<TenantDirectory>>()));
        services.AddSingleton(sp => new TenantDataSources(
            sp.GetRequiredService<ITenantStoreProvider>(), options, sp.GetRequiredService<TimeProvider>()));
        services.AddSingleton<ITenantDirectory>(sp => new ServedTenants(
            sp.GetRequiredService<TenantDirectory>(), sp.GetRequiredService<TenantPlan>()));
        services.AddSingleton(static sp => new TenantOperator(
            sp.GetRequiredService<ITenantCatalog>(), sp.GetRequiredService<ITenantStores>(), sp.GetRequiredService<TenantPlan>()));
        services.AddSingleton(sp => new TenantPlan(sp.GetRequiredService<MigrationRunnerFactory>()));
        services.AddScoped<TenantStoreAccess>();
        services.RemoveAll<ISqlDatabase>();
        services.AddScoped<ISqlDatabase>(sp => new TenantStoreDatabase(
            sp.GetRequiredService<ITenantContext>(),
            sp.GetRequiredService<TenantStoreAccess>(),
            sp.GetRequiredService<TenantDirectory>(),
            sp.GetRequiredService<TenantDataSources>(),
            sp.GetRequiredService<TenantPlan>(),
            sp.GetRequiredService<ISqlOwnStoreDatabase>()));
        services.AddElarionSqlOwnStoreDatabase(sp => sp.GetRequiredService<DbDataSource>());
        // The framework's background workers run their work in every tenant store this node serves (ADR-0164).
        services.AddSingleton<IStoreLoop>(sp => new TenantStoreLoop(
            sp,
            sp.GetRequiredService<TenantDirectory>(),
            sp.GetRequiredService<TenantPlan>(),
            options));
        services.AddSingleton<IStoreIndex>(sp => new TenantStoreIndex(
            sp, sp.GetRequiredService<ISqlOwnStoreDatabase>(), sp.GetRequiredService<TenantDirectory>(),
            sp.GetRequiredService<TenantPlan>(), sp.GetRequiredService<TimeProvider>()));
        // The database commands build a throwaway database with the whole plan: on one database, as a host without
        // tenant stores.
        services.AddSingleton(new OneDatabaseRegistration(OnOneDatabase));
        return services;
    }

    private static void OnOneDatabase(IServiceCollection services) {
        services.RemoveAll<IStoreMigrator>();
        services.RemoveAll<IStoreLoop>();
        services.RemoveAll<IStoreIndex>();
        services.RemoveAll<ISqlDatabase>();
        services.RemoveAll<ISqlOwnStoreDatabase>();
        services.RemoveAll<ISqlOwnStoreSession>();
        services.AddElarionSqlDatabase();
    }
}
