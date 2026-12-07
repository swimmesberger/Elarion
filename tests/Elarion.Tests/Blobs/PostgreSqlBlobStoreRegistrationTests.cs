using AwesomeAssertions;
using Elarion.Blobs;
using Elarion.Blobs.PostgreSql;
using Elarion.Blobs.PostgreSql.Migrations.Blobs;
using Elarion.Migrations;
using Elarion.Sql.PostgreSql;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace Elarion.Tests.Blobs;

public sealed class PostgreSqlBlobStoreRegistrationTests {
    private static ServiceCollection CreateServices() {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddElarionPostgreSql("Host=localhost;Database=elarion");
        return services;
    }

    [Fact]
    public async Task AddElarionPostgreSqlBlobStore_RegistersTheStoreOnTheSqlSession() {
        var services = CreateServices();

        services.AddElarionPostgreSqlBlobStore();

        await using var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<IBlobStore>().Should().BeOfType<PostgreSqlBlobStore>();
        scope.ServiceProvider.GetService<IBlobLifecycle>().Should().BeNull();
        provider.GetRequiredService<TimeProvider>().Should().Be(TimeProvider.System);
    }

    [Fact]
    public async Task AddElarionPostgreSqlBlobLifecycle_RegistersLifecycleAndCollector_OnTheSameScopedStore() {
        var services = CreateServices();

        services.AddElarionPostgreSqlBlobLifecycle(options => options.BatchSize = 7);

        services.Should().ContainSingle(descriptor =>
            descriptor.ServiceType == typeof(IHostedService)
            && descriptor.ImplementationType == typeof(BlobGarbageCollector));

        await using var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<IBlobStore>();
        store.Should().BeOfType<PostgreSqlBlobStore>();
        scope.ServiceProvider.GetRequiredService<IBlobLifecycle>().Should().BeSameAs(store);
        provider.GetRequiredService<BlobGcOptions>().BatchSize.Should().Be(7);
    }

    [Fact]
    public void AddElarionPostgreSqlBlobStore_RegistersItsMigrationStreamAndTableStep_Once() {
        var services = new ServiceCollection();

        services.AddElarionPostgreSqlBlobStore();
        services.AddElarionPostgreSqlBlobLifecycle();

        using var provider = services.BuildServiceProvider();
        var stream = provider.GetServices<MigrationStream>().Should().ContainSingle().Subject;
        stream.Name.Should().Be("Elarion.Blobs");
        stream.Schema.Should().BeNull();
        stream.HistoryTableName.Should().Be("elarion_blobs_schema_history");
        provider.GetServices<ICodeMigration>().Should().ContainSingle()
            .Which.Should().BeOfType<BlobTablesMigration>()
            .Which.Version.Should().Be("1");
    }
}
