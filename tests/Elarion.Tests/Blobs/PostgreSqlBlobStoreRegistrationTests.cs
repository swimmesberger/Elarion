using AwesomeAssertions;
using Elarion.Blobs;
using Elarion.Blobs.PostgreSql;
using Elarion.Blobs.PostgreSql.Migrations.Blobs;
using Elarion.Migrations;
using Elarion.Sql.PostgreSql;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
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
    public void AddElarionPostgreSqlBlobStore_RegistersItsMigrationStreamAndSteps_Once() {
        var services = new ServiceCollection();

        services.AddElarionPostgreSqlBlobStore();
        services.AddElarionPostgreSqlBlobLifecycle();

        using var provider = services.BuildServiceProvider();
        var stream = provider.GetServices<MigrationStream>().Should().ContainSingle().Subject;
        stream.Name.Should().Be("Elarion.Blobs");
        stream.Schema.Should().BeNull();
        stream.HistoryTableName.Should().Be("elarion_blobs_schema_history");
        provider.GetServices<ICodeMigration>().Select(step => (step.GetType(), step.Version)).Should().Equal(
            (typeof(BlobTablesMigration), "1"),
            (typeof(BlobContentRowsMigration), "2"));
    }

    [Fact]
    public void AddElarionPostgreSqlBlobStore_ContentRowSize_DefaultsTo1MiB_AndTakesEveryCallsConfiguration() {
        var services = CreateServices();

        services.AddElarionPostgreSqlBlobStore();
        using (var defaults = services.BuildServiceProvider()) {
            defaults.GetRequiredService<IOptions<PostgreSqlBlobStoreOptions>>().Value.ContentRowSize
                .Should().Be(1024 * 1024);
        }

        services.AddElarionPostgreSqlBlobStore(options => options.ContentRowSize = 256 * 1024);
        using var configured = services.BuildServiceProvider();
        configured.GetRequiredService<IOptions<PostgreSqlBlobStoreOptions>>().Value.ContentRowSize
            .Should().Be(256 * 1024);
    }

    [Theory]
    [InlineData(1023)]
    [InlineData(64 * 1024 * 1024 + 1)]
    public void ContentRowSize_OutsideItsRange_IsRefusedWhenTheOptionsAreBuilt(int rowSize) {
        var services = CreateServices();
        services.AddElarionPostgreSqlBlobStore(options => options.ContentRowSize = rowSize);
        using var provider = services.BuildServiceProvider();

        var build = () => provider.GetRequiredService<IOptions<PostgreSqlBlobStoreOptions>>().Value;

        build.Should().Throw<OptionsValidationException>().Which.Message.Should().Contain("ContentRowSize");
    }
}
