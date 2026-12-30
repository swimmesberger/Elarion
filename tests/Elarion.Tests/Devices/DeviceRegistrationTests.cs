using AwesomeAssertions;
using Elarion.Abstractions.Queues;
using Elarion.ClientCommands.PostgreSql.Migrations;
using Elarion.Connections.PostgreSql.Migrations;
using Elarion.Devices;
using Elarion.Devices.PostgreSql;
using Elarion.Devices.PostgreSql.Migrations;
using Elarion.Devices.PostgreSql.WorkMigrations;
using Elarion.Migrations;
using Elarion.Queues;
using Elarion.Queues.Migrations;
using Elarion.Sql.PostgreSql;
using Elarion.Sql.Tenancy;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Xunit;

namespace Elarion.Tests.Devices;

/// <summary>What the registrations of the devices register, and which options they refuse.</summary>
public sealed class DeviceRegistrationTests {
    [Fact]
    public void ThePostgreSqlStore_TakesThePlaceOfTheOneInMemory_AndKeepsTheOptions() {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddElarionInMemoryDevices(static options => options.CodeLength = 10);

        services.AddElarionPostgreSqlDevices(static options => options.AllowDeviceKeys = true);

        services.Should().ContainSingle(static descriptor => descriptor.ServiceType == typeof(IDevices));
        services.Should().ContainSingle(static descriptor => descriptor.ServiceType == typeof(IDeviceStore))
            .Which.ImplementationType.Should().Be<PostgreSqlDeviceStore>();
        services.Should().ContainSingle(static descriptor => descriptor.ServiceType == typeof(IDeviceCredentialStore))
            .Which.ImplementationType.Should().Be<PostgreSqlDeviceCredentialStore>();
        services.AddElarionPostgreSql("Host=unused");
        // As a host in Development does.
        using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true });
        var options = provider.GetRequiredService<DeviceOptions>();
        options.CodeLength.Should().Be(10);
        options.AllowDeviceKeys.Should().BeTrue();
        provider.GetRequiredService<HmacChallengeVerifier>().Should().NotBeNull();
    }

    [Fact]
    public void ThePostgreSqlStore_RegistersItsMigrationsOnce() {
        var services = new ServiceCollection();

        services.AddElarionPostgreSqlDevices();
        services.AddElarionPostgreSqlDevices();

        using var provider = services.BuildServiceProvider();
        var streams = provider.GetServices<MigrationStream>().ToArray();
        streams.Select(static stream => stream.Name).Should()
            .Equal("Elarion.Devices", "Elarion.Devices.Work", "Elarion.ClientCommands", "Elarion.Queues", "Elarion.Connections");
        streams[1].HistoryTableName.Should().Be("elarion_device_work_schema_history");
        var stream = streams[0];
        stream.Schema.Should().BeNull();
        stream.HistoryTableName.Should().Be("elarion_devices_schema_history");
        provider.GetServices<ICodeMigration>().Select(static step => (step.GetType(), step.Version)).Should().Equal(
            (typeof(DeviceIdentityTablesMigration), "1"), (typeof(DeviceKeyProtectionMigration), "2"),
            (typeof(DevicesTableMigration), "3"), (typeof(DeviceStatusTablesMigration), "4"),
            (typeof(DeviceLinkNumberMigration), "5"), (typeof(DevicesWithoutTenantMigration), "6"), (typeof(DeviceConfigurationTableMigration), "1"),
            (typeof(ClientCommandTableMigration), "1"), (typeof(ClientCommandsWithoutTenantMigration), "2"), (typeof(QueueTablesMigration), "1"), (typeof(QueueExpiryMigration), "2"),
            (typeof(QueueUnreadableMigration), "3"), (typeof(QueueKeysMigration), "4"),
            (typeof(QueueWithoutTenantMigration), "5"), (typeof(ClientCallTableMigration), "1"));
        services.Should().ContainSingle(static descriptor => descriptor.ImplementationType == typeof(DeviceKeyProtectionStart));
        services.Should().ContainSingle(static descriptor => descriptor.ServiceType == typeof(QueueHandlerDescriptor));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Spec0142_FR025_AHostThatHasQueues_KeepsItsOptions(bool queuesFirst) {
        var services = new ServiceCollection();
        services.AddLogging();
        if (queuesFirst) AddQueues();
        services.AddElarionPostgreSqlDevices();
        if (!queuesFirst) AddQueues();

        using var provider = services.BuildServiceProvider();
        var options = provider.GetRequiredService<IOptions<QueuesOptions>>().Value;
        options.LeaseDuration.Should().Be(TimeSpan.FromSeconds(47));
        options.RunWorker.Should().BeFalse("the host runs none here");
        services.Should().ContainSingle(static descriptor => descriptor.ServiceType == typeof(QueueWorker));

        void AddQueues() {
            services.AddElarionQueues(configure: static options => {
                options.RunWorker = false;
                options.LeaseDuration = TimeSpan.FromSeconds(47);
            });
        }
    }

    [Fact]
    public void Spec0142_FR025_StoresAddedAfterTheDevices_GetTheTablesOfTheQueue_WithTheHostsOwnCall() {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddElarionPostgreSqlDevices();
        services.AddElarionTenantStores(PostgreSqlTenantStores.On("Host=localhost;Database=none"));

        services.AddElarionQueues();
        services.AddElarionQueues();

        services.Where(static descriptor => descriptor.ImplementationInstance is MigrationStream { Name: "Elarion.Queues.Catalog" })
            .Should().ContainSingle();
        services.Should().ContainSingle(static descriptor => descriptor.ServiceType == typeof(QueuesOwnStoreTables));
    }

    [Theory]
    [InlineData("abcdefghijkmnp")] // lowercase: redeem uppercases what a person typed
    [InlineData("ABCDEFGHJK-LMN")] // a separator redeem removes
    [InlineData("AABCDEFGHJK")] // twice as likely
    [InlineData("ABC")]
    public void AnAlphabetWhoseCodesCouldNotBeUsedOrWouldBeWeaker_IsRefused(string alphabet) {
        var act = () => new ServiceCollection().AddElarionInMemoryDevices(options => options.CodeAlphabet = alphabet);

        act.Should().Throw<ArgumentException>().WithParameterName("CodeAlphabet");
    }

    [Fact]
    public void UnsafeOptions_AreRefused() {
        Refused(static options => options.CodeLength = 5);
        Refused(static options => options.CodeTimeToLive = TimeSpan.Zero);
        Refused(static options => options.KeySizeBytes = 15);

        static void Refused(Action<DeviceOptions> configure) {
            var act = () => new ServiceCollection().AddElarionInMemoryDevices(configure);
            act.Should().Throw<ArgumentException>();
        }
    }

    [Fact]
    public void OptionsTheHostRegisteredItself_AreRefused() {
        var services = new ServiceCollection();
        services.AddSingleton(static _ => new DeviceOptions());

        var act = () => services.AddElarionInMemoryDevices();

        act.Should().Throw<InvalidOperationException>().WithMessage("*DeviceOptions is registered with a factory*");
    }

    [Fact]
    public async Task DeviceKeys_NeedToBeAllowed() {
        await using var provider = new ServiceCollection().AddElarionInMemoryDevices().BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();
        var devices = scope.ServiceProvider.GetRequiredService<IDevices>();
        var ct = TestContext.Current.CancellationToken;

        var pair = async () => await devices.PairAsync(
            new DevicePairingRequest { Code = "ABCD2345", Credential = DeviceCredentialKind.Key }, ct);
        var verify = async () => await provider.GetRequiredService<HmacChallengeVerifier>()
            .VerifyAsync("d", HmacChallengeVerifier.CreateNonce(), new byte[32], ct);

        await pair.Should().ThrowAsync<InvalidOperationException>().WithMessage("*AllowDeviceKeys*");
        await verify.Should().ThrowAsync<InvalidOperationException>().WithMessage("*AllowDeviceKeys*");
    }
}
