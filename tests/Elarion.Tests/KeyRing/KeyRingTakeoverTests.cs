using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Xml.Linq;
using AwesomeAssertions;
using Elarion.DataProtection.PostgreSql;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.DataProtection.EntityFrameworkCore;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.AspNetCore.DataProtection.Repositories;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace Elarion.Tests.KeyRing;

/// <summary>
/// An existing key ring moves in (spec 0100, FR-026 to FR-029): the host keeps its old configuration for one release, every
/// entry is taken over whatever encrypted it, and the old place is left as it was.
/// </summary>
[Trait("Category", "Integration")]
public sealed class KeyRingTakeoverTests(KeyRingFixture fixture) : IClassFixture<KeyRingFixture>, IDisposable {
    private readonly string _masterKey = MasterKey.Generate();
    private readonly TemporaryDirectory _old = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() {
        _old.Dispose();
    }

    [Fact]
    public async Task Spec0100_FR026_AKeyRingInADirectory_IsTakenOver_AndTheDirectoryIsNoLongerNeeded() {
        var settings = await SettingsAsync(OldDirectory);
        var payload = ProtectBefore(OldDirectory);
        var files = Files();

        await using (var node = await KeyRingNode.StartAsync(settings, Ct)) {
            node.Unprotect(payload).Should().Be("before");
            node.Logs.All.Should().Contain(line => line.Contains("Took 2 entries"), "a key and a revocation");
            var now = DateTimeOffset.UtcNow;
            node.Get<IKeyManager>().CreateNewKey(now, now.AddDays(90));
        }

        Files().Should().Equal(files, "new keys go to the database, and the old place is not changed");
        await using (var again = await KeyRingNode.StartAsync(settings, Ct))
            again.Logs.All.Should().NotContain(line => line.Contains("Took "), "FR-029: there is nothing left to take over");

        (await KeyRingTable.CopiesAsync(settings.Database, Ct)).Should().HaveCount(3);
        await using var without = await KeyRingNode.StartAsync(settings with { Configure = KeyRingStoreTests.Named("Shop") }, Ct);
        without.Unprotect(payload).Should().Be("before");
    }

    [Fact]
    public async Task AHostThatMovedItsKeyRing_AndLosesTheMasterKey_IsRefused_AndDoesNotGoBackToTheOldPlace() {
        var settings = await SettingsAsync(OldDirectory);
        await using (await KeyRingNode.StartAsync(settings, Ct)) { }

        var refusal = await KeyRingNode.RefusalAsync(settings with { MasterKey = null }, Ct);

        refusal.Should().Contain("This database holds the application's key ring").And.Contain("Elarion:KeyRing:MasterKey is not set");
    }

    [Fact]
    public async Task Spec0100_FR026_AKeyRingKeptThroughEfCore_EncryptedWithACertificate_IsTakenOver() {
        using var certificate = Certificate();
        var database = await fixture.CreateDatabaseAsync(Ct);
        await KeyRingTable.ExecuteAsync(database,
            """CREATE TABLE "DataProtectionKeys" ("Id" int GENERATED ALWAYS AS IDENTITY PRIMARY KEY, "FriendlyName" text, "Xml" text)""", Ct);
        var payload = ProtectBefore(OldContext);
        var settings = new KeyRingNodeSettings(database) { MasterKey = _masterKey, Configure = OldContext };

        await using (var node = await KeyRingNode.StartAsync(settings, Ct)) node.Unprotect(payload).Should().Be("before");

        await using var without = await KeyRingNode.StartAsync(settings with { Configure = KeyRingStoreTests.Named("Shop") }, Ct);
        without.Unprotect(payload).Should().Be("before");

        void OldContext(IServiceCollection services) {
            services.AddDbContext<KeysContext>(options => options.UseNpgsql(database));
            services.AddDataProtection().SetApplicationName("Shop").PersistKeysToDbContext<KeysContext>()
                .ProtectKeysWithCertificate(certificate);
        }
    }

    [Fact]
    public async Task Spec0100_FR026_AReadOnlyDirectory_IsTakenOver_AndTheDatabaseMakesNewKeys() {
        var payload = ProtectBefore(OldDirectory);
        var settings = await SettingsAsync(services => {
            services.AddSingleton<IConfiguration>(new ConfigurationBuilder().AddInMemoryCollection(
                new Dictionary<string, string?> { ["ReadOnlyDataProtectionKeyDirectory"] = _old.Info.FullName }).Build());
            services.AddDataProtection().SetApplicationName("Shop");
        });

        await using var node = await KeyRingNode.StartAsync(settings with { WithAddElarion = false }, Ct);

        node.Unprotect(payload).Should().Be("before");
        node.Get<Microsoft.Extensions.Options.IOptions<KeyManagementOptions>>().Value.AutoGenerateKeys.Should().BeTrue();
    }

    [Fact]
    public async Task Spec0100_FR027_AnEntryThatCannotBeDecrypted_RefusesTheStart_AndIsNamed() {
        using var certificate = Certificate();
        ProtectBefore(services => OldDirectory(services, builder => builder.ProtectKeysWithCertificate(certificate)));
        var settings = await SettingsAsync(OldDirectory);
        var files = Files();

        var name = Path.GetFileNameWithoutExtension(_old.Info.GetFiles("key-*.xml").Single().Name);
        (await KeyRingNode.RefusalAsync(settings, Ct)).Should().Contain($"its entry {name} cannot be decrypted");

        (await KeyRingTable.RowsAsync(settings.Database, Ct)).Should().BeEmpty();
        Files().Should().Equal(files);
    }

    [Fact]
    public async Task Spec0100_FR028_AHostThatNeverSetAnApplicationName_IsToldTheNameToSet_AndReadsEverythingOnceItIsSet() {
        using var root = new TemporaryDirectory();
        var payload = ProtectBefore(services => services.AddDataProtection().PersistKeysToFileSystem(_old.Info), root.Info.FullName);
        var settings = await SettingsAsync(services => services.AddDataProtection().PersistKeysToFileSystem(_old.Info)) with {
            ContentRoot = root.Info.FullName
        };
        var name = root.Info.FullName + Path.DirectorySeparatorChar;

        (await KeyRingNode.RefusalAsync(settings, Ct)).Should().Contain($"SetApplicationName(\"{name}\")");

        await using (var named = await KeyRingNode.StartAsync(settings with {
                         Configure = services => services.AddDataProtection().SetApplicationName(name).PersistKeysToFileSystem(_old.Info)
                     }, Ct))
            named.Unprotect(payload).Should().Be("before");

        await using var elsewhere = await KeyRingNode.StartAsync(settings with {
            ContentRoot = null, Configure = KeyRingStoreTests.Named(name)
        }, Ct);
        elsewhere.Unprotect(payload).Should().Be("before");
    }

    [Fact]
    public async Task Spec0100_FR028_AnOldKeyRingUnderAnotherNameThanTheDatabases_IsRefused_InsteadOfAskingForAName() {
        var settings = await SettingsAsync(null);
        await using (var node = await KeyRingNode.StartAsync(settings, Ct)) { }

        ProtectBefore(OldDirectory);

        (await KeyRingNode.RefusalAsync(settings with {
            Configure = services => services.AddDataProtection().PersistKeysToFileSystem(_old.Info)
        }, Ct)).Should().Contain("the two cannot become one");
    }

    [Fact]
    public async Task Spec0100_FR029_TwoNodesThatTakeOverAtOnce_LeaveOneKeyRing() {
        var payload = ProtectBefore(OldDirectory);
        var settings = await SettingsAsync(OldDirectory);
        using var barrier = new Barrier(2);

        var nodes = await Task.WhenAll(Enumerable.Range(0, 2).Select(_ => Task.Run(() => {
            barrier.SignalAndWait(Ct);
            return KeyRingNode.StartAsync(settings, Ct);
        }, Ct)));

        await using var first = nodes[0];
        await using var second = nodes[1];
        first.Unprotect(payload).Should().Be("before");
        second.Unprotect(payload).Should().Be("before");
        (await KeyRingTable.CopiesAsync(settings.Database, Ct)).Should().HaveCount(2);
    }

    // The application as it was before: no package, the key ring where `configure` puts it, one key revoked.
    private static string ProtectBefore(Action<IServiceCollection> configure, string? contentRoot = null) {
        var services = new ServiceCollection();
        services.AddLogging();
        if (contentRoot is not null)
            services.AddSingleton<IHostEnvironment>(new Microsoft.Extensions.Hosting.Internal.HostingEnvironment { ContentRootPath = contentRoot });
        configure(services);
        using var provider = services.BuildServiceProvider();
        var payload = provider.GetRequiredService<IDataProtectionProvider>().CreateProtector("Elarion.Tests.KeyRing").Protect("before");
        provider.GetRequiredService<IKeyManager>().RevokeKey(Guid.CreateVersion7(), "a key that was removed");
        return payload;
    }

    private void OldDirectory(IServiceCollection services) {
        OldDirectory(services, static _ => { });
    }

    private void OldDirectory(IServiceCollection services, Action<IDataProtectionBuilder> encrypt) {
        encrypt(services.AddDataProtection().SetApplicationName("Shop").PersistKeysToFileSystem(_old.Info));
    }

    private List<string> Files() {
        return _old.Info.GetFiles().OrderBy(static file => file.Name, StringComparer.Ordinal)
            .Select(static file => $"{file.Name}: {File.ReadAllText(file.FullName)}").ToList();
    }

    private async Task<KeyRingNodeSettings> SettingsAsync(Action<IServiceCollection>? configure) {
        return new KeyRingNodeSettings(await fixture.CreateDatabaseAsync(Ct)) { MasterKey = _masterKey, Configure = configure };
    }

    private static X509Certificate2 Certificate() {
        using var key = RSA.Create(2048);
        return new CertificateRequest("CN=elarion-tests", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)
            .CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
    }

    private sealed class KeysContext(DbContextOptions<KeysContext> options) : DbContext(options), IDataProtectionKeyContext {
        public DbSet<DataProtectionKey> DataProtectionKeys => Set<DataProtectionKey>();
    }
}
