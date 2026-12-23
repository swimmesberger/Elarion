using AwesomeAssertions;
using Elarion.Abstractions.Hosting;
using Elarion.Abstractions.Protection;
using Elarion.DataProtection;
using Elarion.Devices;
using Elarion.Devices.PostgreSql;
using Elarion.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace Elarion.Tests.Devices;

/// <summary>
/// Spec 0101, FR-004 and FR-005: a host that stores device keys and registered nothing to encrypt them with does not
/// start, in any environment, and the rules for the key ring of protected columns hold for it.
/// </summary>
public sealed class DeviceKeyProtectionStartTests {
    private const string Missing = "*Device keys are stored encrypted, and no IColumnProtector is registered: reference "
                                   + "Elarion.DataProtection and call AddElarionColumnProtection()*";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("Production")]
    [InlineData("Development")]
    public async Task AComposedHost_WithoutAProtector_RefusesToStart_WithTheHostsOtherGaps(string environment) {
        var builder = Builder(environment);
        Compose(builder, PostgreSqlDevicesPackageDefaults.Register);
        builder.Services.AddElarionPostgreSqlDeviceIdentity(); // after AddElarion, as the page shows it

        using var host = builder.Build();
        var act = () => host.StartAsync(Ct);

        (await act.Should().ThrowAsync<InvalidOperationException>()).WithMessage("The host cannot start:" + Missing);
    }

    [Theory]
    [InlineData("Production")]
    [InlineData("Development")]
    public async Task AHostWithoutAddElarion_WithoutAProtector_RefusesToStart(string environment) {
        var builder = Builder(environment);
        builder.Services.AddElarionPostgreSqlDeviceIdentity();

        using var host = builder.Build();
        var act = () => host.StartAsync(Ct);

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage(Missing);
    }

    [Fact]
    public void TheStore_WithoutAProtector_CannotBeUsed() {
        var builder = Builder("Production");
        builder.Services.AddElarionPostgreSqlDeviceIdentity();
        using var host = builder.Build();

        var act = () => host.Services.GetRequiredService<IDeviceKeyStore>();

        act.Should().Throw<ColumnProtectionException>().WithMessage(Missing);
    }

    [Fact]
    public async Task AHostWithAnotherKeyStore_IsNotChecked() {
        var builder = Builder("Production");
        Compose(builder, PostgreSqlDevicesPackageDefaults.Register);
        builder.Services.AddElarionDeviceIdentity();
        builder.Services.AddElarionInMemoryDeviceIdentityStores();

        using var host = builder.Build();
        await host.StartAsync(Ct);
        await host.StopAsync(Ct);
    }

    [Fact]
    public async Task OutsideDevelopment_AKeyRingThatIsNotPersisted_RefusesToStart() {
        var builder = Builder("Production");
        Compose(builder, elarion => {
            PostgreSqlDevicesPackageDefaults.Register(elarion);
            DataProtectionPackageDefaults.Register(elarion);
        });
        builder.Services.AddElarionPostgreSqlDeviceIdentity();
        builder.Services.AddElarionColumnProtection();

        using var host = builder.Build();
        var act = () => host.StartAsync(Ct);

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*persisted Data Protection key ring*");
    }

    private static HostApplicationBuilder Builder(string environment) {
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings { EnvironmentName = environment });
        builder.Services.AddLogging();
        return builder;
    }

    private static void Compose(IHostApplicationBuilder builder, Action<IElarionBuilder> compose) {
        ElarionComposition.Compose(builder, static elarion => elarion.UseInMemory(), compose, static (services, validate) =>
            services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = validate, ValidateOnBuild = validate }));
    }
}
