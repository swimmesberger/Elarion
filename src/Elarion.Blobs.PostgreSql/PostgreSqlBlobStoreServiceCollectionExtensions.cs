using Elarion;
using Elarion.Blobs;
using Elarion.Blobs.PostgreSql;
using Elarion.Blobs.PostgreSql.Migrations.Blobs;
using Elarion.Migrations;
using Elarion.Sql.Stores;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

// A registration extension lives in the namespace of the type it extends (ADR-0189).
// ReSharper disable once CheckNamespace
namespace Microsoft.Extensions.DependencyInjection;

/// <summary>
/// Registers the PostgreSQL blob store, written once against the SQL session (ADR-0145).
/// </summary>
/// <remarks>
/// The store needs no connection configuration of its own: it writes on the scope's <c>ISqlSession</c>, and streaming
/// reads open a dedicated connection from the database's data source. The host registers its PostgreSQL database for
/// the SQL session (<c>AddElarionPostgreSql</c>), with or without EF Core contexts on it, and runs the migration plan
/// (<c>AddElarionMigrations</c>), which creates the tables.
/// </remarks>
public static class PostgreSqlBlobStoreServiceCollectionExtensions {
    /// <summary>
    /// Registers <see cref="IBlobStore"/> on PostgreSQL and the migration stream <c>Elarion.Blobs</c> that creates
    /// <c>stored_blobs</c> and <c>blob_contents</c>.
    /// </summary>
    /// <param name="services">The service collection to add blob storage to.</param>
    /// <param name="configure">
    /// Optional configuration of <see cref="PostgreSqlBlobStoreOptions"/>, such as the size of a content row; each call
    /// adds its configuration, so a later call may change what an earlier one set.
    /// </param>
    /// <returns>The same service collection for chaining.</returns>
    public static IServiceCollection AddElarionPostgreSqlBlobStore(
        this IServiceCollection services,
        Action<PostgreSqlBlobStoreOptions>? configure = null) {
        ArgumentNullException.ThrowIfNull(services);

        services.AddOptions<PostgreSqlBlobStoreOptions>();
        if (configure is not null) services.Configure(configure);
        services.TryAddEnumerable(ServiceDescriptor
            .Singleton<IValidateOptions<PostgreSqlBlobStoreOptions>, PostgreSqlBlobStoreOptionsValidator>());

        services.TryAddSingleton(TimeProvider.System);
        services.TryAddScoped<PostgreSqlBlobStore>();
        services.TryAddScoped<IBlobStore>(provider => provider.GetRequiredService<PostgreSqlBlobStore>());

        StoreDatabase.AddStream(services, BlobMigrations.Stream);
        services.AddCodeMigration<BlobTablesMigration>();
        services.AddCodeMigration<BlobContentRowsMigration>();

        return services;
    }

    /// <summary>
    /// Registers the blob lifecycle (<see cref="IBlobLifecycle"/>) plus the background garbage collector that reclaims
    /// expired pending blobs, on top of <see cref="AddElarionPostgreSqlBlobStore(IServiceCollection, Action{PostgreSqlBlobStoreOptions}?)"/>.
    /// </summary>
    /// <param name="services">The service collection to add the lifecycle to.</param>
    /// <param name="configure">Optional configuration of <see cref="BlobGcOptions"/>.</param>
    /// <returns>The same service collection for chaining.</returns>
    /// <remarks>
    /// <see cref="IBlobLifecycle"/> is the same scoped store as <see cref="IBlobStore"/>, on the scope's SQL session, so
    /// a commit joins the caller's unit of work when one is open. Use this instead of
    /// <see cref="AddElarionPostgreSqlBlobStore(IServiceCollection, Action{PostgreSqlBlobStoreOptions}?)"/> when an upload transport produces pending blobs
    /// that must be committed or reclaimed.
    /// </remarks>
    public static IServiceCollection AddElarionPostgreSqlBlobLifecycle(
        this IServiceCollection services,
        Action<BlobGcOptions>? configure = null) {
        ArgumentNullException.ThrowIfNull(services);

        services.AddElarionPostgreSqlBlobStore();

        services.TryAddScoped<IBlobLifecycle>(provider => provider.GetRequiredService<PostgreSqlBlobStore>());
        // Idempotent, so repeated wiring (for example via AddElarionPostgreSqlStagedUploads) never registers a second
        // collector.
        services.AddElarionBlobGarbageCollection(configure);

        return services;
    }
}
