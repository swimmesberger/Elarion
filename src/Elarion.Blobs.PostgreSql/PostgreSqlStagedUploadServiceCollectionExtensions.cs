using Elarion;
using Elarion.Blobs;
using Elarion.Blobs.PostgreSql;
using Elarion.Blobs.PostgreSql.Migrations.StagedUploads;
using Elarion.Migrations;
using Elarion.Sql.Stores;
using Microsoft.Extensions.DependencyInjection.Extensions;

// A registration extension lives in the namespace of the type it extends (ADR-0189).
// ReSharper disable once CheckNamespace
namespace Microsoft.Extensions.DependencyInjection;

/// <summary>
/// Registers the durable PostgreSQL staged-upload store, written once against the SQL session (ADR-0145).
/// </summary>
public static class PostgreSqlStagedUploadServiceCollectionExtensions {
    /// <summary>
    /// Replaces the in-memory staged-upload store with the durable PostgreSQL staging store, registers the migration
    /// stream <c>Elarion.Blobs.StagedUploads</c> that creates <c>staged_uploads</c> and the background collector for
    /// expired and completed sessions, and wires the PostgreSQL blob lifecycle plus its pending-blob garbage collector.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="configureGc">Optional configuration of the session <see cref="StagedUploadGcOptions"/>.</param>
    /// <param name="configureBlobGc">Optional configuration of the pending-blob <see cref="BlobGcOptions"/>.</param>
    /// <returns>The same service collection for chaining.</returns>
    /// <remarks>
    /// A completed staged upload is written as a <b>pending</b> blob, so this method also calls
    /// <see cref="PostgreSqlBlobStoreServiceCollectionExtensions.AddElarionPostgreSqlBlobLifecycle(IServiceCollection, Action{BlobGcOptions}?)"/>
    /// (idempotent) to register the blob store, its migration stream, the <see cref="IBlobLifecycle"/> commit path, and
    /// the <c>BlobGarbageCollector</c> that reclaims those pending blobs; otherwise an abandoned upload would leak its
    /// pending blob forever, since the session collector never touches the produced blob.
    /// </remarks>
    public static IServiceCollection AddElarionPostgreSqlStagedUploads(
        this IServiceCollection services,
        Action<StagedUploadGcOptions>? configureGc = null,
        Action<BlobGcOptions>? configureBlobGc = null) {
        ArgumentNullException.ThrowIfNull(services);

        // Replace the in-memory default registered by AddElarionStagedUploads.
        services.RemoveAll<IStagedUploadStore>();
        services.AddScoped<IStagedUploadStore, PostgreSqlStagedUploadStore>();

        services.TryAddSingleton(TimeProvider.System);
        services.AddElarionStagedUploadGarbageCollection(configureGc);

        StoreDatabase.AddStream(services, StagedUploadMigrations.Stream);
        services.AddCodeMigration<StagedUploadTableMigration>();
        services.AddCodeMigration<StagedUploadContentRowsMigration>();
        services.AddCodeMigration<StagedUploadPlaceMigration>();

        // A completed staged upload produces a pending blob; without the blob lifecycle and its collector an abandoned
        // upload would leak that blob forever. AddElarionPostgreSqlBlobLifecycle is idempotent if the host already
        // wired it.
        services.AddElarionPostgreSqlBlobLifecycle(configureBlobGc);

        return services;
    }
}
