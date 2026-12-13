using AwesomeAssertions;
using Elarion.Abstractions.Hosting;
using Elarion.Abstractions.Protection;
using Elarion.DataProtection;
using Elarion.Hosting;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace Elarion.Tests.Protection;

/// <summary>
/// Spec 0056, "Refuse a host that cannot protect": the composition refuses a host whose composed module injects
/// <see cref="IColumnProtector"/> without one, the package's defaults register it, and outside Development a key ring
/// that is not persisted refuses the start. The tests hand the composition what a module's generated registration
/// records, and call the package defaults the generated composition calls.
/// </summary>
public sealed class ProtectedColumnStartTests : IDisposable {
    private readonly DirectoryInfo _keyRing = Directory.CreateTempSubdirectory("elarion-column-start-keys-");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() {
        _keyRing.Delete(true);
    }

    [Fact]
    public void AModuleThatProtectsColumns_WithoutAProtector_RefusesToBuild_NamingTheType() {
        var builder = Builder(Environments.Production);
        Compose(builder, UseProtectedColumns);

        var act = () => builder.Build();

        act.Should().Throw<InvalidOperationException>().WithMessage(
            "The host cannot start:*Type UpstreamSecrets of module AiGateway protects columns, and no IColumnProtector "
            + "is registered: reference Elarion.DataProtection, or register an IColumnProtector*");
    }

    [Fact]
    public async Task ReferencingThePackage_RegistersTheProtector_WithoutACall() {
        var builder = Builder(Environments.Production);
        builder.Services.AddDataProtection().PersistKeysToFileSystem(_keyRing);
        Compose(builder, elarion => {
            UseProtectedColumns(elarion);
            DataProtectionPackageDefaults.Register(elarion);
        });

        using var host = builder.Build();
        await host.StartAsync(Ct);

        host.Services.GetRequiredService<IColumnProtector>().Should().BeOfType<DataProtectionColumnProtector>();
        await host.StopAsync(Ct);
    }

    [Fact]
    public void ThePackage_RegistersNothing_WhenNoComposedModuleProtectsColumns() {
        var builder = Builder(Environments.Production);
        Compose(builder, DataProtectionPackageDefaults.Register);

        builder.Services.Should().NotContain(descriptor => descriptor.ServiceType == typeof(IColumnProtector));
    }

    [Fact]
    public async Task OutsideDevelopment_AKeyRingThatIsNotPersisted_RefusesToStart() {
        var builder = Builder(Environments.Production);
        Compose(builder, elarion => {
            UseProtectedColumns(elarion);
            DataProtectionPackageDefaults.Register(elarion);
        });

        using var host = builder.Build();
        var act = () => host.StartAsync(Ct);

        (await act.Should().ThrowAsync<InvalidOperationException>())
            .WithMessage("*Protected columns need a persisted Data Protection key ring outside Development*PersistKeysTo*");
    }

    [Fact]
    public async Task AProtectorTheHostRegistered_IsCheckedToo() {
        var builder = Builder(Environments.Production);
        builder.Services.AddElarionColumnProtection();
        Compose(builder, DataProtectionPackageDefaults.Register);

        using var host = builder.Build();
        var act = () => host.StartAsync(Ct);

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*persisted Data Protection key ring*");
    }

    [Fact]
    public async Task InDevelopment_TheFallbackKeyRing_Starts() {
        var builder = Builder(Environments.Development);
        Compose(builder, elarion => {
            UseProtectedColumns(elarion);
            DataProtectionPackageDefaults.Register(elarion);
        });

        using var host = builder.Build();
        await host.StartAsync(Ct);
        await host.StopAsync(Ct);
    }

    [Fact]
    public async Task AnotherProtector_IsNotTheKeyRingChecksBusiness() {
        var builder = Builder(Environments.Production);
        builder.Services.AddSingleton<IColumnProtector, OtherProtector>();
        Compose(builder, elarion => {
            UseProtectedColumns(elarion);
            DataProtectionPackageDefaults.Register(elarion);
        });

        using var host = builder.Build();
        await host.StartAsync(Ct);

        host.Services.GetRequiredService<IColumnProtector>().Should().BeOfType<OtherProtector>();
        await host.StopAsync(Ct);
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

    // What a module's generated registration records for a type that injects the protector.
    private static void UseProtectedColumns(IElarionBuilder elarion) {
        elarion.Services.AddSingleton(new ElarionCapabilityUse {
            Capability = ElarionCapability.ProtectedColumns, Module = "AiGateway", Handler = "UpstreamSecrets"
        });
    }

    private sealed class OtherProtector : IColumnProtector {
        public ProtectedValue Protect(string purpose, string plaintext) {
            throw new NotSupportedException();
        }

        public ColumnUnprotectResult Unprotect(string purpose, ProtectedValue value) {
            throw new NotSupportedException();
        }
    }
}
