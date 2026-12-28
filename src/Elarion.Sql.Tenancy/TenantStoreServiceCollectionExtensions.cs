using System.Data.Common;
using Elarion.Abstractions.Jobs;
using Elarion.Abstractions.MultiTenancy;
using Elarion.Abstractions.Serialization;
using Elarion.Migrations;
using Elarion.Sql.Stores;
using Elarion.Sql.Tenancy.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

namespace Elarion.Sql.Tenancy;

/// <summary>Registers a store per tenant (ADR-0160).</summary>
public static class TenantStoreServiceCollectionExtensions {
    /// <summary>
    /// Keeps a store per tenant over the database the provider registered, which becomes the tenant catalog: the scope's
    /// <see cref="ISqlSession"/> is its tenant's store, opened through <paramref name="provider"/>, and refused without a
    /// tenant; the <see cref="ISqlCatalogSession"/> is the catalog; the migration plan runs the catalog's steps there and
    /// then the tenant's on every active tenant's store. With <see cref="TenantStoreOptions.Tenant"/> set, the configured
    /// database is that one tenant's store and the catalog both, and nothing else changes for the application.
    /// </summary>
    /// <remarks>
    /// Called by the provider's registration (<c>AddElarionPostgreSqlTenantStores</c>, <c>AddElarionSqliteTenantStores</c>)
    /// after it registered the catalog's database and the tenant context (<c>AddElarionTenantScoping</c>), whose resolver
    /// decides each request's tenant; an application calls those. It registers <see cref="ITenantCatalog"/>,
    /// <see cref="ITenantStores"/>, <see cref="ITenantLoop"/> and <see cref="ITenantJobs"/>, and, for a store
    /// per tenant, the loop across stores (<see cref="IStoreLoop"/>) through which the framework's background workers reach
    /// every tenant store (ADR-0164).
    /// </remarks>
    /// <param name="services">The service collection, with the catalog's database registered.</param>
    /// <param name="provider">The provider half: where a tenant's store goes and how it is made.</param>
    /// <param name="configure">Configures the stores.</param>
    /// <returns>The service collection.</returns>
    public static IServiceCollection AddElarionTenantStores(
        this IServiceCollection services,
        Func<IServiceProvider, ITenantStoreProvider> provider,
        Action<TenantStoreOptions>? configure = null) {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(provider);
        if (services.Any(descriptor => descriptor.ServiceType == typeof(TenantStoreOptions)))
            throw new InvalidOperationException("A store per tenant is registered once.");

        var options = new TenantStoreOptions();
        configure?.Invoke(options);
        if (options.Tenant is not null) TenantIds.Validate(options.Tenant);
        ArgumentOutOfRangeException.ThrowIfLessThan(options.MigrationConcurrency, 1, nameof(options.MigrationConcurrency));
        ArgumentOutOfRangeException.ThrowIfLessThan(options.BackgroundConcurrency, 1,
            nameof(options.BackgroundConcurrency));
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(options.CatalogRefreshInterval, TimeSpan.Zero,
            nameof(options.CatalogRefreshInterval));
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(options.PoolIdleTimeout, TimeSpan.Zero,
            nameof(options.PoolIdleTimeout));

        services.AddSingleton(options);
        services.TryAddSingleton(TimeProvider.System);
        StoreDatabase.AddStream(services, TenantCatalogMigrations.Stream);
        services.AddCodeMigration<TenantCatalogTablesMigration>();

        services.AddSingleton<ITenantStoreProvider>(provider);
        services.AddSingleton(sp => new SqlTenantCatalog(
            sp.GetRequiredService<ISqlCatalogDatabase>(), sp.GetRequiredService<TimeProvider>()));
        services.AddSingleton<ITenantCatalog>(sp => sp.GetRequiredService<SqlTenantCatalog>());
        services.AddSingleton(sp => new TenantStores(
            sp,
            sp.GetRequiredService<MigrationRunnerFactory>(),
            sp.GetRequiredService<ITenantStoreProvider>(),
            sp.GetRequiredService<SqlTenantCatalog>(),
            sp.GetService<TenantDirectory>(),
            sp.GetService<TenantDataSources>(),
            options,
            sp.GetService<ILogger<TenantStores>>()));
        services.AddSingleton<ITenantStores>(sp => sp.GetRequiredService<TenantStores>());
        services.AddSingleton<ITenantStoreMigrator>(sp => sp.GetRequiredService<TenantStores>());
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

        if (options.Tenant is { } tenant) {
            // An instance for one tenant: every scope is inside it, and the configured database is its store.
            services.RemoveAll<ITenantResolver>();
            services.AddSingleton<ITenantResolver>(new FixedTenantResolver(tenant));
        }
        else {
            services.AddSingleton(sp => new TenantDirectory(
                sp.GetRequiredService<DbDataSource>(), options, sp.GetRequiredService<TimeProvider>(),
                sp.GetService<ILogger<TenantDirectory>>()));
            services.AddSingleton(sp => new TenantDataSources(
                sp.GetRequiredService<ITenantStoreProvider>(), options, sp.GetRequiredService<TimeProvider>()));
            services.AddSingleton(sp => new TenantPlan(sp.GetRequiredService<MigrationRunnerFactory>()));
            services.AddScoped<TenantStoreAccess>();
            services.RemoveAll<ISqlDatabase>();
            services.AddScoped<ISqlDatabase>(sp => new TenantStoreDatabase(
                sp.GetRequiredService<ITenantContext>(),
                sp.GetRequiredService<TenantStoreAccess>(),
                sp.GetRequiredService<TenantDirectory>(),
                sp.GetRequiredService<TenantDataSources>(),
                sp.GetRequiredService<TenantPlan>(),
                sp.GetRequiredService<ISqlCatalogDatabase>()));
            services.AddElarionSqlCatalogDatabase(sp => sp.GetRequiredService<DbDataSource>());
            // The framework's background workers run their work in every tenant store this node serves (ADR-0164). An
            // instance for one tenant registers none: its workers run on the one database, inside its tenant.
            services.AddSingleton<IStoreLoop>(sp => new TenantStoreLoop(
                sp,
                sp.GetRequiredService<TenantDirectory>(),
                sp.GetRequiredService<TenantPlan>(),
                options));
        }

        // The database commands build a throwaway database with the whole plan: on one database, as a host without
        // tenant stores.
        services.AddSingleton(new OneDatabaseRegistration(OnOneDatabase));
        return services;
    }

    private static void OnOneDatabase(IServiceCollection services) {
        services.RemoveAll<ITenantStoreMigrator>();
        services.RemoveAll<IStoreLoop>();
        if (!services.Any(descriptor => descriptor.ServiceType == typeof(TenantStoreAccess))) return;

        services.RemoveAll<ISqlDatabase>();
        services.RemoveAll<ISqlCatalogDatabase>();
        services.RemoveAll<ISqlCatalogSession>();
        services.AddElarionSqlDatabase();
    }

    private sealed class FixedTenantResolver(string tenantId) : ITenantResolver {
        public string Resolve() {
            return tenantId;
        }
    }
}
