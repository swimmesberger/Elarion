using AwesomeAssertions;
using Elarion.Migrations;
using Elarion.Sql.PostgreSql;
using Elarion.WebDav;
using Elarion.WebDav.PostgreSql;
using Elarion.WebDav.PostgreSql.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Xunit;

namespace Elarion.Tests.WebDav;

public sealed class WebDavPostgreSqlRegistrationTests {
    [Fact]
    public async Task AddElarionPostgreSqlWebDav_ReplacesTheInMemoryStore_WithAScopedStoreOnTheSession_AndAppliesTheOptions() {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddElarionPostgreSql("Host=localhost;Database=elarion");
        services.AddElarionInMemoryDavStore();
        services.AddElarionPostgreSqlWebDav(configure: options => options.MaxJournalRowsPerCollection = 42);

        services.Should().ContainSingle(descriptor => descriptor.ServiceType == typeof(IDavCollectionStore))
            .Which.Lifetime.Should().Be(ServiceLifetime.Scoped);
        await using var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<IDavCollectionStore>().Should().BeOfType<PostgreSqlDavCollectionStore>();
        provider.GetRequiredService<IOptions<WebDavOptions>>().Value.MaxJournalRowsPerCollection.Should().Be(42);
    }

    [Fact]
    public void AddElarionPostgreSqlWebDav_RegistersItsMigrationStreamAndTableStep_Once() {
        var services = new ServiceCollection();

        services.AddElarionPostgreSqlWebDav();
        services.AddElarionPostgreSqlWebDav();

        using var provider = services.BuildServiceProvider();
        var stream = provider.GetServices<MigrationStream>().Should().ContainSingle().Subject;
        stream.Name.Should().Be("Elarion.WebDav");
        stream.Schema.Should().BeNull();
        stream.HistoryTableName.Should().Be("elarion_webdav_schema_history");
        provider.GetServices<ICodeMigration>().Should().ContainSingle()
            .Which.Should().BeOfType<DavStoreTablesMigration>()
            .Which.Version.Should().Be("1");
    }
}
