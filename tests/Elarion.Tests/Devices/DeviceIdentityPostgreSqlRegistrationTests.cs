using AwesomeAssertions;
using Elarion.Devices;
using Elarion.Devices.PostgreSql;
using Elarion.Devices.PostgreSql.Migrations;
using Elarion.Migrations;
using Elarion.Tests.Protection;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Elarion.Tests.Devices;

/// <summary>What <c>AddElarionPostgreSqlDeviceIdentity</c> registers (ADR-0145).</summary>
public sealed class DeviceIdentityPostgreSqlRegistrationTests {
    [Fact]
    public void Registration_ReplacesTheInMemoryStores_WithTheSessionStores() {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(ProtectionTestKeys.Ephemeral());
        services.AddElarionInMemoryDeviceIdentityStores();

        services.AddElarionPostgreSqlDeviceIdentity(options => options.CodeLength = 10);

        services.Should().ContainSingle(descriptor => descriptor.ServiceType == typeof(IDeviceKeyStore))
            .Which.ImplementationType.Should().Be<PostgreSqlDeviceKeyStore>();
        services.Should().ContainSingle(descriptor => descriptor.ServiceType == typeof(IPairingCodeStore))
            .Which.ImplementationType.Should().Be<PostgreSqlPairingCodeStore>();
        using var provider = services.BuildServiceProvider();
        provider.GetRequiredService<DeviceProvisioningOptions>().CodeLength.Should().Be(10);
        provider.GetRequiredService<IDevicePairingService>().Should().NotBeNull();
    }

    [Fact]
    public void Registration_RegistersItsMigrationStreamAndTableStep_Once() {
        var services = new ServiceCollection();

        services.AddElarionPostgreSqlDeviceIdentity();
        services.AddElarionPostgreSqlDeviceIdentity();

        using var provider = services.BuildServiceProvider();
        var stream = provider.GetServices<MigrationStream>().Should().ContainSingle().Subject;
        stream.Name.Should().Be("Elarion.Devices");
        stream.Schema.Should().BeNull();
        stream.HistoryTableName.Should().Be("elarion_devices_schema_history");
        provider.GetServices<ICodeMigration>().Select(static step => (step.GetType(), step.Version)).Should().Equal(
            (typeof(DeviceIdentityTablesMigration), "1"), (typeof(DeviceKeyProtectionMigration), "2"));
        services.Should().ContainSingle(descriptor => descriptor.ImplementationType == typeof(DeviceKeyProtectionStart));
    }
}
