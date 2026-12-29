using AwesomeAssertions;
using Elarion.Abstractions.Hosting;
using Elarion.DataProtection.PostgreSql;
using Elarion.Hosting;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.DataProtection.Infrastructure;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.AspNetCore.DataProtection.Repositories;
using Microsoft.AspNetCore.DataProtection.XmlEncryption;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Xunit;

namespace Elarion.Tests.KeyRing;

/// <summary>What the start refuses before it touches a database (spec 0100, FR-013, FR-014, FR-032), and the registration.</summary>
public sealed class KeyRingStartTests {
    // Nothing listens there: a refusal that came from the database would say so.
    private const string NoServer = "Host=127.0.0.1;Port=1;Username=nobody;Timeout=1";

    private static readonly string Key = MasterKey.Generate();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static TheoryData<string?, string?, string> Refused => new() {
        { null, null, "Elarion:KeyRing:MasterKey is not set (as an environment variable Elarion__KeyRing__MasterKey)" },
        { "", null, "Elarion:KeyRing:MasterKey is not set" },
        { null, Key, "Elarion:KeyRing:MasterKey is not set" },
        { "a password", null, "Elarion:KeyRing:MasterKey is not a master key" },
        { Key[..^1], null, "Elarion:KeyRing:MasterKey is a damaged master key" },
        { Key, "a password", "Elarion:KeyRing:PreviousMasterKey is not a master key" },
        { Key, Key, "hold the same master key" }
    };

    [Theory]
    [MemberData(nameof(Refused))]
    public async Task Spec0100_FR013_FR014_AMissingOrWrongMasterKey_RefusesTheStart(string? masterKey, string? previous, string message) {
        foreach (var withAddElarion in new[] { true, false }) {
            var refusal = await KeyRingNode.RefusalAsync(new KeyRingNodeSettings(NoServer) {
                MasterKey = masterKey, PreviousMasterKey = previous, WithAddElarion = withAddElarion, ApplyMigrations = false
            }, Ct);

            refusal.Should().Contain(message);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnEncryptorReplacedAfterThePackageSetIt_RefusesTheStart(bool withAddElarion) {
        await using var node = KeyRingNode.Build(new KeyRingNodeSettings(NoServer) { MasterKey = Key });
        node.Get<IOptions<KeyManagementOptions>>().Value.XmlEncryptor.Should().BeOfType<HandledByTheStoreEncryptor>();
        var settings = new KeyRingNodeSettings(NoServer) { MasterKey = Key, WithAddElarion = withAddElarion, ApplyMigrations = false };

        await using var replaced = KeyRingNode.Build(settings);
        replaced.Get<IOptions<KeyManagementOptions>>().Value.XmlEncryptor = new NullXmlEncryptor();

        KeyRingConfiguration.Gap(replaced.Services).Should().Contain("replaced the repository or the encryptor");
    }

    [Fact]
    public async Task Spec0100_FR032_OnSqlite_AMasterKeyIsRefused_AndToldWhatToUse_AndWithoutOneTheKeyRingStaysWhereItWas() {
        using var refused = SqliteHost(Environments.Production, Key);
        using var production = SqliteHost(Environments.Production, null);
        using var development = SqliteHost(Environments.Development, null);

        (await FluentActions.Invoking(() => refused.StartAsync(Ct)).Should().ThrowAsync<InvalidOperationException>())
            .WithMessage("*Elarion:KeyRing:MasterKey is set*this host runs on SQLite*PersistKeysToFileSystem*");
        foreach (var host in new[] { production, development }) {
            await host.StartAsync(Ct);
            host.Services.GetService<SqlKeyRingStore>().Should().BeNull();
            await host.StopAsync(Ct);
        }
    }

    [Fact]
    public async Task AKeyRingTheHostPutElsewhere_StaysThere_UntilAMasterKeyIsSet() {
        using var directory = new TemporaryDirectory();
        var settings = new KeyRingNodeSettings(NoServer) {
            ApplyMigrations = false,
            Configure = services => services.AddDataProtection().PersistKeysToFileSystem(directory.Info)
        };

        await using var kept = KeyRingNode.Build(settings);
        await using var moved = KeyRingNode.Build(settings with { MasterKey = Key });

        kept.Get<IOptions<KeyManagementOptions>>().Value.Should().Match<KeyManagementOptions>(static options =>
            options.XmlRepository is FileSystemXmlRepository && options.XmlEncryptor == null);
        kept.Get<IApplicationDiscriminator>().Discriminator.Should().Be(KeyRingApplicationName.ContentRoot(kept.Get<IHostEnvironment>()),
            "what the key ring protected before the package came still opens");
        moved.Get<IOptions<KeyManagementOptions>>().Value.XmlRepository.Should().BeOfType<SqlKeyRingRepository>();
        moved.Get<IApplicationDiscriminator>().Discriminator.Should().Be(KeyRingApplicationName.Unset);
    }

    [Fact]
    public async Task AHostThatAsksForTheKeyRingByTheCall_NeedsAMasterKey_WhereverItsKeyRingWas() {
        using var directory = new TemporaryDirectory();

        var refusal = await KeyRingNode.RefusalAsync(new KeyRingNodeSettings(NoServer) {
            WithAddElarion = false, ApplyMigrations = false,
            Configure = services => services.AddDataProtection().PersistKeysToFileSystem(directory.Info)
        }, Ct);

        refusal.Should().Contain("Elarion:KeyRing:MasterKey is not set");
    }

    [Fact]
    public void AHostWithoutADatabase_KeepsItsKeyRingWhereItWas() {
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings { EnvironmentName = Environments.Production });
        Compose(builder, static elarion => elarion.UseInMemory());

        builder.Services.Should().NotContain(static descriptor => descriptor.ServiceType == typeof(SqlKeyRingStore));
    }

    [Fact]
    public void TheRegistration_AddsNothingTwice_AndConfigurationWinsOverCode() {
        var configured = MasterKey.Generate();
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Elarion:KeyRing:MasterKey"] = configured }).Build();
        var services = new ServiceCollection();
        services.AddElarionPostgreSqlKeyRing(configuration);
        var hosted = services.Count(static descriptor => descriptor.ServiceType == typeof(IHostedService));

        services.AddElarionPostgreSqlKeyRing(configure: static options => {
            options.MasterKey = "from code";
            options.PreviousMasterKey = "only in code";
        });

        services.Count(static descriptor => descriptor.ServiceType == typeof(IHostedService)).Should().Be(hosted);
        services.Count(static descriptor => descriptor.ServiceType == typeof(IElarionCommand)).Should().Be(1);
        using var provider = services.BuildServiceProvider();
        var options = provider.GetRequiredService<IOptions<KeyRingOptions>>().Value;
        options.MasterKey.Should().Be(configured);
        options.PreviousMasterKey.Should().Be("only in code");
    }

    private static IHost SqliteHost(string environment, string? masterKey) {
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings { EnvironmentName = environment });
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?> { ["Elarion:KeyRing:MasterKey"] = masterKey });
        Compose(builder, static elarion => elarion.UseSqlite("Data Source=:memory:"));
        return builder.Build();
    }

    private static void Compose(HostApplicationBuilder builder, Action<IElarionBuilder> configure) {
        ElarionComposition.Compose(builder, configure, DataProtectionPostgreSqlPackageDefaults.Register,
            static (services, _) => services.BuildServiceProvider());
    }
}
