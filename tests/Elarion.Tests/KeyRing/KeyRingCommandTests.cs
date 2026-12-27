using System.Text.Json;
using AwesomeAssertions;
using Elarion.Abstractions.Hosting;
using Elarion.DataProtection.PostgreSql;
using Elarion.Settings;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace Elarion.Tests.KeyRing;

/// <summary>The <c>key-ring</c> commands (spec 0100, FR-018, FR-025, FR-030, FR-031), run over a node's registrations.</summary>
[Trait("Category", "Integration")]
public sealed class KeyRingCommandTests(KeyRingFixture fixture) : IClassFixture<KeyRingFixture> {
    private readonly string _masterKey = MasterKey.Generate();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Spec0100_FR031_Check_SaysThatEveryEntryOpens_AndChangesNothing() {
        var settings = await SettingsAsync();
        await using (var node = await KeyRingNode.StartAsync(settings, Ct)) { }

        var before = await KeyRingTable.RowsAsync(settings.Database, Ct);

        // With a new master key beside the old one too: a host would add copies, the command must not.
        foreach (var checkedWith in new[] { settings, settings with { MasterKey = MasterKey.Generate(), PreviousMasterKey = _masterKey } }) {
            var text = await RunAsync(checkedWith, "check");
            var json = await RunAsync(checkedWith, "check", "--json");

            text.ExitCode.Should().Be(0, text.Error);
            text.Output.Should().Contain("The one entry opens.").And.Contain(KeyRingStoreTests.Id(_masterKey))
                .And.Contain("Application name: Elarion.DataProtection.PostgreSql").And.MatchRegex(@"active \d{4}-\d\d-\d\d to \d{4}-\d\d-\d\d");
            json.ExitCode.Should().Be(0);
            using var document = JsonDocument.Parse(json.Output);
            document.RootElement.GetProperty("opens").GetBoolean().Should().BeTrue();
            var entry = document.RootElement.GetProperty("entries").EnumerateArray().Single();
            entry.GetProperty("masterKeyIds").EnumerateArray().Single().GetString().Should().Be(KeyRingStoreTests.Id(_masterKey));
            entry.GetProperty("expiresAt").GetDateTimeOffset().Should().BeAfter(DateTimeOffset.UtcNow.AddDays(80));
        }

        (await KeyRingTable.RowsAsync(settings.Database, Ct)).Should().Equal(before);
    }

    [Fact]
    public async Task Spec0100_FR031_Check_TellsDoesNotOpen_FromCouldNotBeChecked() {
        var settings = await SettingsAsync();
        var noTable = await RunAsync(settings, "check");
        await using (var node = await KeyRingNode.StartAsync(settings, Ct)) { }

        var wrong = await RunAsync(settings with { MasterKey = MasterKey.Generate() }, "check", "--json");
        var otherName = await RunAsync(settings with { Configure = KeyRingStoreTests.Named("Blog") }, "check");
        var noKey = await RunAsync(settings with { MasterKey = null }, "check");
        var noServer = await RunAsync(settings with { Database = "Host=127.0.0.1;Port=1;Username=nobody;Timeout=2" }, "check");
        var usage = await RunAsync(settings, "check", "--everything");

        wrong.ExitCode.Should().Be(1);
        JsonDocument.Parse(wrong.Output).RootElement.GetProperty("opens").GetBoolean().Should().BeFalse();
        otherName.ExitCode.Should().Be(1);
        otherName.Output.Should().Contain("SetApplicationName(\"Elarion.DataProtection.PostgreSql\")");
        new[] { noTable, noKey, noServer, usage }.Select(static result => result.ExitCode).Should().OnlyContain(static code => code == 2);
        noTable.Error.Should().Contain("db migrate");
        noKey.Error.Should().Contain("Elarion:KeyRing:MasterKey is not set");
        noServer.Error.Should().StartWith("key-ring check could not be run");
    }

    [Fact]
    public async Task Spec0100_FR025_RevokeKeys_EndsWhatTheOldKeysSigned_AndStoredSecretsStillOpen() {
        var settings = await SettingsAsync() with { Configure = static services => services.AddElarionSettingsDataProtection() };
        string cookie, setting;
        await using (var node = await KeyRingNode.StartAsync(settings, Ct)) {
            cookie = node.Protect("signed in");
            setting = node.Get<ISettingValueProtector>().Protect("Mail:Password", "secret");
        }

        var before = await KeyRingTable.RowsAsync(settings.Database, Ct);
        var refused = await RunAsync(settings, "revoke-keys");
        refused.ExitCode.Should().Be(1);
        refused.Error.Should().Contain("--force");
        (await KeyRingTable.RowsAsync(settings.Database, Ct)).Should().Equal(before);

        var revoked = await RunAsync(settings, "revoke-keys", "--force");

        revoked.ExitCode.Should().Be(0, revoked.Error);
        revoked.Output.Should().Contain("Restart every node");
        (await KeyRingTable.CopiesAsync(settings.Database, Ct)).Should().HaveCount(3).And.ContainSingle(static name => name.StartsWith("revocation-2"));
        await using (var node = await KeyRingNode.StartAsync(settings, Ct)) {
            FluentActions.Invoking(() => node.Unprotect(cookie)).Should().Throw<Exception>("the key is revoked");
            node.Unprotect(node.Protect("new")).Should().Be("new");
            var read = node.Get<ISettingValueProtector>().Unprotect("Mail:Password", setting);
            read.Plaintext.Should().Be("secret");
            read.RequiresReprotection.Should().BeTrue();
        }

        (await RunAsync(settings, "check")).Output.Should().Contain(", revoked").And.Contain("All 3 entries open.");
        (await RunAsync(settings with { MasterKey = null, Environment = Environments.Development }, "revoke-keys")).ExitCode
            .Should().Be(2, "the keys on this machine are not the ones the operator means");
    }

    // The registrations of a node that is not started, as the command line has them; every output is searched for the keys.
    internal static async Task<(int ExitCode, string Output, string Error)> RunAsync(KeyRingNodeSettings settings, params string[] args) {
        await using var node = KeyRingNode.Build(settings);
        var command = node.Registrations.Select(static descriptor => descriptor.IsKeyedService ? null : descriptor.ImplementationInstance)
            .OfType<KeyRingCommands>().Single();
        var result = await RunAsync(command, node.Registrations, node.Get<IHostEnvironment>(), args);
        node.ShouldNotReveal(result.Output + result.Error);
        return result;
    }

    internal static async Task<(int ExitCode, string Output, string Error)> RunAsync(IElarionCommand command, IServiceCollection services,
        IHostEnvironment environment, params string[] args) {
        var output = new StringWriter();
        var error = new StringWriter();
        var exitCode = await command.RunAsync(new ElarionCommandContext {
            Services = services, Configuration = new ConfigurationBuilder().Build(), Environment = environment,
            Arguments = ["key-ring", .. args], Output = output, Error = error
        }, Ct);
        return (exitCode, output.ToString(), error.ToString());
    }

    private async Task<KeyRingNodeSettings> SettingsAsync() {
        return new KeyRingNodeSettings(await fixture.CreateDatabaseAsync(Ct)) { MasterKey = _masterKey };
    }
}
