using AwesomeAssertions;
using Elarion.Migrations;
using Elarion.Settings;
using Elarion.Settings.DataProtection;
using Elarion.Sql.PostgreSql;
using Elarion.Sql.Sqlite;
using Elarion.WebPush;
using Elarion.WebPush.Sql;
using Elarion.WebPush.Sql.Migrations;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace Elarion.Tests.WebPush;

public sealed class SqlWebPushRegistrationTests {
    private static ServiceCollection CreateServices(bool sqlite = false) {
        var services = new ServiceCollection();
        services.AddLogging();
        if (sqlite) services.AddElarionSqlite("Data Source=:memory:");
        else services.AddElarionPostgreSql("Host=localhost;Database=elarion");
        services.AddSingleton<ISettingValueProtector>(
            new DataProtectionSettingValueProtector(new EphemeralDataProtectionProvider()));
        return services;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AddElarionSqlWebPush_ReplacesTheInMemoryStores_EitherOrder(bool sqlite) {
        var before = CreateServices(sqlite);
        before.AddElarionWebPush(options => options.Subject = "mailto:ops@example.com");
        before.AddElarionSqlWebPush();

        var after = CreateServices(sqlite);
        after.AddElarionSqlWebPush(options => options.Subject = "mailto:ops@example.com");
        after.AddElarionWebPush();

        foreach (var services in new[] { before, after }) {
            await using var provider = services.BuildServiceProvider();
            await using var scope = provider.CreateAsyncScope();
            scope.ServiceProvider.GetRequiredService<IPushSubscriptionStore>().Should().BeOfType<SqlPushSubscriptionStore>();
            provider.GetRequiredService<IVapidKeyStore>().Should().BeOfType<SqlVapidKeyStore>();
        }
    }

    [Fact]
    public async Task AddElarionSqlWebPush_PassesScopeValidation() {
        var services = CreateServices();
        services.AddElarionSqlWebPush(options => options.Subject = "mailto:ops@example.com");

        // The subscription store is scoped (it writes on the scope's session), and nothing that outlives a scope may
        // hold it; the key store is a singleton that opens a scope of its own per operation.
        var build = () => services.BuildServiceProvider(
            new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true });

        await using var provider = build.Should().NotThrow().Subject;
        await using var scope = provider.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<IWebPushSender>().Should().NotBeNull();
    }

    [Fact]
    public void AddElarionSqlWebPush_RegistersItsMigrationStreamTableStepAndWarmUp_Once() {
        var services = new ServiceCollection();

        services.AddElarionSqlWebPush(options => options.Subject = "mailto:ops@example.com");
        services.AddElarionSqlWebPush();

        using var provider = services.BuildServiceProvider();
        var stream = provider.GetServices<MigrationStream>().Should().ContainSingle().Subject;
        stream.Name.Should().Be("Elarion.WebPush");
        stream.Schema.Should().BeNull();
        stream.HistoryTableName.Should().Be("elarion_webpush_schema_history");
        provider.GetServices<ICodeMigration>().Should().ContainSingle()
            .Which.Should().BeOfType<WebPushTablesMigration>()
            .Which.Version.Should().Be("1");
        services.Count(descriptor => descriptor.ServiceType == typeof(IHostedService)
                                     && descriptor.ImplementationType == typeof(VapidKeyWarmUp))
            .Should().Be(1);
    }

    [Fact]
    public async Task VapidKeyStore_WithoutAProtector_FailsClosed() {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddElarionPostgreSql("Host=localhost;Database=elarion");
        services.AddElarionSqlWebPush(options => options.Subject = "mailto:ops@example.com");
        await using var provider = services.BuildServiceProvider();

        var act = () => provider.GetRequiredService<IVapidKeyStore>();

        act.Should().Throw<SettingProtectionException>().WithMessage("*ISettingValueProtector*");
    }
}
