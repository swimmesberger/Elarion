using AwesomeAssertions;
using Elarion.Blobs;
using Elarion.Blobs.PostgreSql;
using Elarion.Blobs.PostgreSql.Migrations.Blobs;
using Elarion.Blobs.PostgreSql.Migrations.StagedUploads;
using Elarion.Blobs.Tus;
using Elarion.Migrations;
using Elarion.Sql.PostgreSql;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace Elarion.Tests.Blobs;

/// <summary>
/// Registration tests for the durable PostgreSQL staged-upload store. In particular, verifies that
/// <c>AddElarionPostgreSqlStagedUploads</c> also wires the pending-blob lifecycle and its garbage collector, so a
/// doc-following host does not leak the pending blobs that completed uploads produce, that repeated wiring never
/// registers duplicate collectors, and that both migration streams join the plan once.
/// </summary>
public sealed class PostgreSqlStagedUploadRegistrationTests {
    private static ServiceCollection CreateServices() {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddElarionPostgreSql("Host=localhost;Database=elarion");
        // AddElarionResumableBlobUploads registers the in-memory staging default (and its collector) first.
        services.AddElarionResumableBlobUploads();
        return services;
    }

    [Fact]
    public async Task AddElarionPostgreSqlStagedUploads_ReplacesStore_AndWiresBothCollectorsOnce() {
        var services = CreateServices();

        services.AddElarionPostgreSqlStagedUploads();

        // The session collector is registered exactly once even though both registrations wire it.
        services.Should().ContainSingle(descriptor =>
            descriptor.ServiceType == typeof(IHostedService)
            && descriptor.ImplementationType == typeof(StagedUploadGarbageCollector));

        // The pending-blob lifecycle and its collector are wired too, so abandoned pending blobs produced by completed
        // uploads are reclaimed rather than leaked forever.
        services.Should().ContainSingle(descriptor =>
            descriptor.ServiceType == typeof(IHostedService)
            && descriptor.ImplementationType == typeof(BlobGarbageCollector));

        await using var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<IStagedUploadStore>().Should().BeOfType<PostgreSqlStagedUploadStore>();
        scope.ServiceProvider.GetRequiredService<IBlobStore>().Should().BeOfType<PostgreSqlBlobStore>();
        scope.ServiceProvider.GetRequiredService<IBlobLifecycle>().Should().BeOfType<PostgreSqlBlobStore>();
    }

    [Fact]
    public void AddElarionPostgreSqlStagedUploads_HonorsGcConfiguration() {
        var services = CreateServices();

        services.AddElarionPostgreSqlStagedUploads(
            gc => gc.BatchSize = 9,
            blobGc => blobGc.BatchSize = 11);

        using var provider = services.BuildServiceProvider();
        // The explicit configuration wins over the defaults AddElarionResumableBlobUploads registered earlier.
        provider.GetRequiredService<StagedUploadGcOptions>().BatchSize.Should().Be(9);
        provider.GetRequiredService<BlobGcOptions>().BatchSize.Should().Be(11);
    }

    [Fact]
    public void AddElarionPostgreSqlStagedUploads_RegistersBothMigrationStreamsAndSteps_Once() {
        var services = new ServiceCollection();

        services.AddElarionPostgreSqlStagedUploads();
        services.AddElarionPostgreSqlStagedUploads();

        using var provider = services.BuildServiceProvider();
        provider.GetServices<MigrationStream>()
            .Select(stream => (stream.Name, stream.HistoryTableName, stream.Schema))
            .Should().BeEquivalentTo([
                ("Elarion.Blobs.StagedUploads", "elarion_staged_uploads_schema_history", (string?)null),
                ("Elarion.Blobs", "elarion_blobs_schema_history", (string?)null)
            ]);
        provider.GetServices<ICodeMigration>().Select(step => step.GetType()).Should()
            .BeEquivalentTo([
                typeof(StagedUploadTableMigration), typeof(StagedUploadContentRowsMigration),
                typeof(StagedUploadPlaceMigration),
                typeof(BlobTablesMigration), typeof(BlobContentRowsMigration)
            ]);
        // The staged-upload steps change blob_contents, so the blob stream runs first.
        provider.GetServices<MigrationStream>().Single(stream => stream.Name == "Elarion.Blobs.StagedUploads")
            .DependsOn.Should().Equal("Elarion.Blobs");
    }
}
