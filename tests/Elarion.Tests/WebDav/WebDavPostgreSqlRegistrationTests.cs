using AwesomeAssertions;
using Elarion.CalDav;
using Elarion.CardDav;
using Elarion.Migrations;
using Elarion.Sql.PostgreSql;
using Elarion.Tests.CalDav;
using Elarion.Tests.CardDav;
using Elarion.WebDav;
using Elarion.WebDav.PostgreSql;
using Elarion.WebDav.PostgreSql.Migrations;
using Microsoft.Extensions.Configuration;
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

    [Fact]
    public async Task ASourceThatPublishes_BringsTheStoreAndItsTables() {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddElarionPostgreSql("Host=localhost;Database=elarion");
        services.AddElarionCalDav();
        services.AddElarionCardDav();
        services.Should().NotContain(static descriptor => descriptor.ServiceType == typeof(IDavCollectionStore));

        services.AddElarionCalDavSource<MyShiftCalendars>();
        services.AddElarionCardDavSource<CustomerAddressBooks>();

        services.Should().ContainSingle(static descriptor => descriptor.ServiceType == typeof(IDavCollectionStore));
        await using var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<IDavCollectionStore>().Should().BeOfType<PostgreSqlDavCollectionStore>();
        provider.GetServices<MigrationStream>().Should().ContainSingle().Which.Name.Should().Be("Elarion.WebDav");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void TheInMemoryStore_BeforeOrAfterTheSource_LeavesNoTables(bool before) {
        var services = new ServiceCollection();
        services.AddElarionCalDav();
        if (before) services.AddElarionInMemoryDavStore();
        services.AddElarionCalDavSource<MyShiftCalendars>();
        if (!before) services.AddElarionInMemoryDavStore();

        using var provider = services.BuildServiceProvider();
        provider.GetServices<IDavCollectionStore>().Should().ContainSingle().Which.Should().BeOfType<InMemoryDavCollectionStore>();
        provider.GetServices<MigrationStream>().Should().BeEmpty();
        provider.GetServices<ICodeMigration>().Should().BeEmpty();
    }

    [Fact]
    public void TheOptions_AreReadFromTheHostsConfiguration_WhichWinsOverCode() {
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> {
            ["WebDav:Prefix"] = "/sync", ["CalDav:FeedsEnabled"] = "false", ["CalDav:CalendarExpand:MaxOccurrences"] = "7",
            ["CardDav:ContactRead:MaxContacts"] = "5"
        }).Build());
        services.AddElarionCalDav();
        services.AddElarionCardDav();
        services.AddElarionWebDav(static options => {
            options.Prefix = "/code";
            options.MaxXmlDepth = 9;
        });

        using var provider = services.BuildServiceProvider();
        provider.GetRequiredService<IOptions<WebDavOptions>>().Value.Should().Match<WebDavOptions>(static options =>
            options.Prefix == "/sync" && options.MaxXmlDepth == 9);
        provider.GetRequiredService<IOptions<CalDavOptions>>().Value.Should().Match<CalDavOptions>(static options =>
            !options.FeedsEnabled && options.CalendarExpand.MaxOccurrences == 7);
        provider.GetRequiredService<IOptions<CardDavOptions>>().Value.ContactRead.MaxContacts.Should().Be(5);
    }
}
