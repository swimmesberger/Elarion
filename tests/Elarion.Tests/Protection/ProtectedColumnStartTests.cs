using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Xml.Linq;
using AwesomeAssertions;
using Elarion.Abstractions.Hosting;
using Elarion.Abstractions.Protection;
using Elarion.DataProtection;
using Elarion.Hosting;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.AspNetCore.DataProtection.Repositories;
using Microsoft.AspNetCore.DataProtection.XmlEncryption;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace Elarion.Tests.Protection;

/// <summary>
/// Spec 0056, "Refuse a host that cannot protect": the composition refuses a host whose composed module injects
/// <see cref="IColumnProtector"/> without one, the package's defaults register it, and outside Development a key ring
/// that is not persisted, or that rests in a store other than the file system without an encryptor, refuses the start.
/// The tests hand the composition what a module's generated registration records, and call the package defaults the
/// generated composition calls.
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

    // A confidential mail is a protected column of the mail package, which no module of the application injects a protector for.
    [Fact]
    public void AModuleThatSendsMails_GetsTheProtector_ForItsConfidentialOnes() {
        var builder = Builder(Environments.Development);
        Compose(builder, elarion => {
            elarion.Services.AddSingleton(new ElarionCapabilityUse {
                Capability = ElarionCapability.Mail, Module = "Accounts", Handler = "RequestPasswordReset"
            });
            DataProtectionPackageDefaults.Register(elarion);
        });

        builder.Services.Should().ContainSingle(descriptor => descriptor.ServiceType == typeof(IColumnProtector));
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
    public async Task Spec0155_FR004_AModuleThatIsSwitchedOff_ProtectsNothingHere_AndAsksForNoKeyRing() {
        var builder = Builder(Environments.Production);
        Compose(builder, static elarion => {
            UseProtectedColumns(elarion, static use => use with { IsModuleSwitchedOff = true });
            DataProtectionPackageDefaults.Register(elarion);
        });

        using var host = builder.Build();
        await host.StartAsync(Ct);

        host.Services.GetRequiredService<IColumnProtector>().Should().BeOfType<DataProtectionColumnProtector>();
        await host.StopAsync(Ct);
    }

    [Fact]
    public async Task AUseThatMayGoWithoutAProtector_StillAsksForAKeyRing_ForThereIsOne() {
        // What it encrypted would be lost with the keys.
        var builder = Builder(Environments.Production);
        Compose(builder, static elarion => {
            UseProtectedColumns(elarion, static use => use with { IsOptional = true });
            DataProtectionPackageDefaults.Register(elarion);
        });

        using var host = builder.Build();
        var act = () => host.StartAsync(Ct);

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*need a persisted Data Protection key ring*");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AProtectorTheHostRegisteredItself_AsksForAKeyRing_WhoeverUsesIt(bool before) {
        var builder = Builder(Environments.Production);
        if (before) builder.Services.AddElarionColumnProtection();
        Compose(builder, DataProtectionPackageDefaults.Register);
        if (!before) builder.Services.AddElarionColumnProtection();

        using var host = builder.Build();
        var act = () => host.StartAsync(Ct);

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*need a persisted Data Protection key ring*");
    }

    [Fact]
    public async Task OutsideDevelopment_AKeyRingInAStore_WithoutAnEncryptor_RefusesToStart() {
        var builder = Builder(Environments.Production);
        PersistKeysToAStore(builder.Services);
        Compose(builder, elarion => {
            UseProtectedColumns(elarion);
            DataProtectionPackageDefaults.Register(elarion);
        });

        using var host = builder.Build();
        var act = () => host.StartAsync(Ct);

        (await act.Should().ThrowAsync<InvalidOperationException>()).WithMessage(
            "*Protected columns need a Data Protection key ring that is encrypted at rest outside Development*"
            + "ProtectKeysWith*");
    }

    [Fact]
    public async Task OutsideDevelopment_AKeyRingInAStore_WithTheNullEncryptor_RefusesToStart() {
        var builder = Builder(Environments.Production);
        PersistKeysToAStore(builder.Services);
        builder.Services.Configure<KeyManagementOptions>(static options => options.XmlEncryptor = new NullXmlEncryptor());
        Compose(builder, elarion => {
            UseProtectedColumns(elarion);
            DataProtectionPackageDefaults.Register(elarion);
        });

        using var host = builder.Build();
        var act = () => host.StartAsync(Ct);

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*key ring that is encrypted at rest*");
    }

    [Fact]
    public async Task OutsideDevelopment_AKeyRingInAStore_WithAnEncryptor_Starts_AndProtects() {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=elarion-tests", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));

        var builder = Builder(Environments.Production);
        PersistKeysToAStore(builder.Services).ProtectKeysWithCertificate(certificate);
        Compose(builder, elarion => {
            UseProtectedColumns(elarion);
            DataProtectionPackageDefaults.Register(elarion);
        });

        using var host = builder.Build();
        await host.StartAsync(Ct);

        var protector = host.Services.GetRequiredService<IColumnProtector>();
        protector.Unprotect("upstreams.secret/1", protector.Protect("upstreams.secret/1", "sk-live-123")).Plaintext
            .Should().Be("sk-live-123");
        await host.StopAsync(Ct);
    }

    [Fact]
    public async Task InDevelopment_AKeyRingInAStore_WithoutAnEncryptor_Starts() {
        var builder = Builder(Environments.Development);
        PersistKeysToAStore(builder.Services);
        Compose(builder, elarion => {
            UseProtectedColumns(elarion);
            DataProtectionPackageDefaults.Register(elarion);
        });

        using var host = builder.Build();
        await host.StartAsync(Ct);
        await host.StopAsync(Ct);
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

    // A key ring persisted anywhere but the file system, as PersistKeysToDbContext does.
    private static IDataProtectionBuilder PersistKeysToAStore(IServiceCollection services) {
        services.Configure<KeyManagementOptions>(static options => options.XmlRepository = new StoreKeyRing());
        return services.AddDataProtection();
    }

    // What a module's generated registration records for a type that injects the protector.
    private static void UseProtectedColumns(IElarionBuilder elarion) {
        UseProtectedColumns(elarion, static use => use);
    }

    private static void UseProtectedColumns(IElarionBuilder elarion, Func<ElarionCapabilityUse, ElarionCapabilityUse> how) {
        elarion.Services.AddSingleton(how(new ElarionCapabilityUse {
            Capability = ElarionCapability.ProtectedColumns, Module = "AiGateway", Handler = "UpstreamSecrets"
        }));
    }

    private sealed class StoreKeyRing : IXmlRepository {
        private readonly Lock _gate = new();
        private readonly List<XElement> _elements = [];

        public IReadOnlyCollection<XElement> GetAllElements() {
            lock (_gate)
                return [.. _elements.Select(static element => new XElement(element))];
        }

        public void StoreElement(XElement element, string friendlyName) {
            lock (_gate)
                _elements.Add(new XElement(element));
        }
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
