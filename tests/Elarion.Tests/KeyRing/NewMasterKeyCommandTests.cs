using AwesomeAssertions;
using Elarion.DataProtection.PostgreSql;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Hosting.Internal;
using Xunit;

namespace Elarion.Tests.KeyRing;

/// <summary><c>key-ring new-master-key</c> (spec 0100, FR-030): no database, no configuration, and no key in a log.</summary>
public sealed class NewMasterKeyCommandTests : IDisposable {
    private readonly TemporaryDirectory _directory = new();

    public void Dispose() {
        _directory.Dispose();
    }

    [Fact]
    public async Task Spec0100_FR030_InATerminal_ItPrintsAMasterKey_AndSaysToStoreIt() {
        var (exitCode, output, error) = await RunAsync(terminal: true, "new-master-key");

        exitCode.Should().Be(0);
        MasterKey.Parse(output, "output").Id.Should().NotBeEmpty();
        error.Should().Contain("password manager").And.NotContain("elmk1_");
    }

    [Fact]
    public async Task Spec0100_FR030_InAPipeline_ItPrintsNone_Fails_AndNamesTheOption() {
        var (exitCode, output, error) = await RunAsync(terminal: false, "new-master-key");

        exitCode.Should().Be(1);
        output.Should().BeEmpty();
        error.Should().Contain("--output <file>").And.NotContain("elmk1_");
    }

    [Fact]
    public async Task Spec0100_FR030_WithAFile_ItWritesOneOnlyTheOwnerReads_AndOverwritesNone() {
        var path = Path.Combine(_directory.Info.FullName, "master-key");

        var (exitCode, output, error) = await RunAsync(terminal: false, "new-master-key", "--output", path);

        exitCode.Should().Be(0, error);
        output.Should().Contain(path).And.NotContain("elmk1_");
        var written = await File.ReadAllTextAsync(path, TestContext.Current.CancellationToken);
        MasterKey.Parse(written, "file").Id.Should().NotBeEmpty();
        if (!OperatingSystem.IsWindows())
            File.GetUnixFileMode(path).Should().Be(UnixFileMode.UserRead | UnixFileMode.UserWrite);

        var second = await RunAsync(terminal: true, "new-master-key", "--output", path);

        second.ExitCode.Should().Be(1);
        second.Error.Should().Contain("exists already");
        (await File.ReadAllTextAsync(path, TestContext.Current.CancellationToken)).Should().Be(written);
    }

    [Fact]
    public async Task AnUnknownCommand_IsAUsageError_AndHelpNamesTheFour() {
        (await RunAsync(terminal: true, "rotate")).ExitCode.Should().Be(2);
        var help = await RunAsync(terminal: true, "help");

        help.ExitCode.Should().Be(0);
        help.Output.Should().ContainAll("new-master-key", "check", "retire-master-key", "revoke-keys");
    }

    private static Task<(int ExitCode, string Output, string Error)> RunAsync(bool terminal, params string[] args) {
        return KeyRingCommandTests.RunAsync(new KeyRingCommands(() => terminal), new ServiceCollection(),
            new HostingEnvironment { EnvironmentName = Environments.Production }, args);
    }
}
