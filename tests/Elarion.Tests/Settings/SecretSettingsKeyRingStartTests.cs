using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Xml.Linq;
using AwesomeAssertions;
using Elarion.Abstractions.Hosting;
using Elarion.Hosting;
using Elarion.Settings;
using Elarion.Settings.DataProtection;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.AspNetCore.DataProtection.Repositories;
using Microsoft.AspNetCore.DataProtection.XmlEncryption;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace Elarion.Tests.Settings;

/// <summary>
/// Secret settings share the key ring of protected columns, and its start checks (ADR-0227): outside Development a
/// host whose setting protector is the Data Protection one refuses to start when the key ring is not persisted, or
/// rests in a store other than the file system without an encryptor. The tests call the package defaults the
/// generated composition calls.
/// </summary>
public sealed class SecretSettingsKeyRingStartTests : IDisposable {
    private readonly DirectoryInfo _keyRing = Directory.CreateTempSubdirectory("elarion-settings-start-keys-");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() {
        _keyRing.Delete(true);
    }

    [Fact]
    public async Task OutsideDevelopment_AKeyRingThatIsNotPersisted_RefusesToStart() {
        var builder = Builder(Environments.Production);
        ProtectSecretSettings(builder.Services);
        Compose(builder);

        using var host = builder.Build();
        var act = () => host.StartAsync(Ct);

        (await act.Should().ThrowAsync<InvalidOperationException>())
            .WithMessage("*Secret settings need a persisted Data Protection key ring outside Development*PersistKeysTo*");
    }

    [Fact]
    public async Task OutsideDevelopment_AKeyRingOnTheFileSystem_Starts() {
        var builder = Builder(Environments.Production);
        builder.Services.AddDataProtection().PersistKeysToFileSystem(_keyRing);
        ProtectSecretSettings(builder.Services);
        Compose(builder);

        using var host = builder.Build();
        await host.StartAsync(Ct);
        await host.StopAsync(Ct);
    }

    [Fact]
    public async Task OutsideDevelopment_AKeyRingInAStore_WithoutAnEncryptor_RefusesToStart() {
        var builder = Builder(Environments.Production);
        PersistKeysToAStore(builder.Services);
        ProtectSecretSettings(builder.Services);
        Compose(builder);

        using var host = builder.Build();
        var act = () => host.StartAsync(Ct);

        (await act.Should().ThrowAsync<InvalidOperationException>()).WithMessage(
            "*Secret settings need a Data Protection key ring that is encrypted at rest outside Development*"
            + "ProtectKeysWith*");
    }

    [Fact]
    public async Task OutsideDevelopment_AKeyRingInAStore_WithTheNullEncryptor_RefusesToStart() {
        var builder = Builder(Environments.Production);
        PersistKeysToAStore(builder.Services);
        builder.Services.Configure<KeyManagementOptions>(static options => options.XmlEncryptor = new NullXmlEncryptor());
        ProtectSecretSettings(builder.Services);
        Compose(builder);

        using var host = builder.Build();
        var act = () => host.StartAsync(Ct);

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*key ring that is encrypted at rest*");
    }

    [Fact]
    public async Task OutsideDevelopment_AKeyRingInAStore_WithAnEncryptor_Starts() {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=elarion-tests", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));

        var builder = Builder(Environments.Production);
        PersistKeysToAStore(builder.Services).ProtectKeysWithCertificate(certificate);
        ProtectSecretSettings(builder.Services);
        Compose(builder);

        using var host = builder.Build();
        await host.StartAsync(Ct);
        await host.StopAsync(Ct);
    }

    [Fact]
    public async Task InDevelopment_TheFallbackKeyRing_Starts() {
        var builder = Builder(Environments.Development);
        ProtectSecretSettings(builder.Services);
        Compose(builder);

        using var host = builder.Build();
        await host.StartAsync(Ct);
        await host.StopAsync(Ct);
    }

    [Fact]
    public async Task AnotherProtector_IsNotTheKeyRingChecksBusiness() {
        var builder = Builder(Environments.Production);
        builder.Services.AddSingleton<ISettingValueProtector, OtherProtector>();
        ProtectSecretSettings(builder.Services);
        Compose(builder);

        using var host = builder.Build();
        await host.StartAsync(Ct);

        host.Services.GetRequiredService<ISettingValueProtector>().Should().BeOfType<OtherProtector>();
        await host.StopAsync(Ct);
    }

    [Fact]
    public async Task AHostThatProtectsNoSettings_IsNotChecked() {
        var builder = Builder(Environments.Production);
        Compose(builder);

        using var host = builder.Build();
        await host.StartAsync(Ct);
        await host.StopAsync(Ct);
    }

    private static HostApplicationBuilder Builder(string environment) {
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings { EnvironmentName = environment });
        builder.Services.AddLogging();
        return builder;
    }

    // The start check is what is under test, not the re-protection of stored secrets at start.
    private static void ProtectSecretSettings(IServiceCollection services) {
        services.AddElarionSettingsDataProtection(static options => options.ReprotectOnStartup = false);
    }

    private static void Compose(IHostApplicationBuilder builder) {
        ElarionComposition.Compose(builder, static elarion => elarion.UseInMemory(),
            SettingsDataProtectionPackageDefaults.Register, static (services, validate) =>
                services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = validate, ValidateOnBuild = validate }));
    }

    // A key ring persisted anywhere but the file system, as PersistKeysToDbContext does.
    private static IDataProtectionBuilder PersistKeysToAStore(IServiceCollection services) {
        services.Configure<KeyManagementOptions>(static options => options.XmlRepository = new StoreKeyRing());
        return services.AddDataProtection();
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

    private sealed class OtherProtector : ISettingValueProtector {
        public string Scheme => "other.v1";

        public string Protect(string purpose, string plaintext) {
            throw new NotSupportedException();
        }

        public SettingUnprotectResult Unprotect(string purpose, string payload) {
            throw new NotSupportedException();
        }
    }
}
