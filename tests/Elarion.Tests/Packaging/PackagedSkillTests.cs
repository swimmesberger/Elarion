using System.Diagnostics;
using System.IO.Compression;
using System.Text.RegularExpressions;
using AwesomeAssertions;
using Xunit;

namespace Elarion.Tests.Packaging;

/// <summary>
/// The skill for coding agents that the <c>Elarion</c> package carries (ADR-0242): the packed package holds every file
/// of the skill at the path the installers read, and the skill links nothing that only exists in this repository.
/// </summary>
public sealed partial class PackagedSkillTests : IDisposable {
    private const string PackageFolder = "skills/elarion/";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly string _directory = Directory.CreateTempSubdirectory("elarion-packaged-skill-").FullName;

    public void Dispose() {
        Directory.Delete(_directory, recursive: true);
    }

    [Fact]
    public async Task TheElarionPackage_CarriesEveryFileOfTheSkill() {
        var root = FindRepositoryRoot();
        await PackAsync(root);

        var skill = SkillFolder(root);
        var expected = Directory.EnumerateFiles(skill, "*", SearchOption.AllDirectories)
            .ToDictionary(file => PackageFolder + Path.GetRelativePath(skill, file).Replace('\\', '/'), File.ReadAllBytes);
        expected.Should().ContainKey(PackageFolder + "SKILL.md");

        using var package = ZipFile.OpenRead(Directory.GetFiles(_directory, "Elarion.*.nupkg").Should().ContainSingle().Subject);
        var packed = package.Entries.Where(static entry => entry.FullName.StartsWith("skills/", StringComparison.Ordinal))
            .ToDictionary(static entry => entry.FullName);
        packed.Keys.Should().BeEquivalentTo(expected.Keys);
        foreach (var (path, content) in expected) {
            using var buffer = new MemoryStream();
            await using (var stream = packed[path].Open())
                await stream.CopyToAsync(buffer, Ct);
            buffer.ToArray().Should().Equal(content, path);
        }
    }

    [Fact]
    public void TheSkill_LinksNothingThatOnlyExistsInThisRepository() {
        var skill = SkillFolder(FindRepositoryRoot());
        foreach (var file in Directory.EnumerateFiles(skill, "*.md", SearchOption.AllDirectories)) {
            var text = File.ReadAllText(file);

            RepositoryPath().Matches(text).Select(static match => match.Value)
                .Should().BeEmpty("an application has no samples, docs or src folder of Elarion; link the URL in " + file);

            foreach (var target in RelativeLink().Matches(text).Select(static match => match.Groups["target"].Value)) {
                var path = Path.GetFullPath(target, Path.GetDirectoryName(file)!);
                path.Should().StartWith(skill + Path.DirectorySeparatorChar, "the package carries only the skill's folder");
                File.Exists(path).Should().BeTrue($"{file} links {target}");
            }
        }
    }

    // A repository folder named as code, `samples/Billing`, instead of linked by its URL.
    [GeneratedRegex(@"`(?:samples|docs|src|tests|specs)/[^`]*`")]
    private static partial Regex RepositoryPath();

    // A markdown link that is neither a URL nor an anchor of the same page.
    [GeneratedRegex(@"\]\((?!https?://|#)(?<target>[^)#\s]+)")]
    private static partial Regex RelativeLink();

    private async Task PackAsync(string root) {
        var dotnet = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") is { Length: > 0 } hostPath ? hostPath : "dotnet";
        var startInfo = new ProcessStartInfo(dotnet) {
            RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, WorkingDirectory = root
        };
        foreach (var argument in (string[])[
                     "pack", Path.Combine(root, "src", "Elarion", "Elarion.csproj"), "--configuration", TestConfiguration,
                     "--no-build", "--output", _directory, "-p:PackageVersion=0.1.0-packaged-skill"
                 ])
            startInfo.ArgumentList.Add(argument);
        startInfo.Environment["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";
        startInfo.Environment["DOTNET_NOLOGO"] = "1";

        using var process = Process.Start(startInfo)!;
        var standardOutput = process.StandardOutput.ReadToEndAsync(Ct);
        var standardError = process.StandardError.ReadToEndAsync(Ct);
        await process.WaitForExitAsync(Ct);
        process.ExitCode.Should().Be(0, $"{await standardOutput}\n{await standardError}");
    }

    private static string SkillFolder(string root) => Path.Combine(root, ".agents", "skills", "elarion");

    private static string TestConfiguration =>
        new DirectoryInfo(AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar)).Parent?.Name ?? "Debug";

    private static string FindRepositoryRoot() {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent) {
            if (File.Exists(Path.Combine(directory.FullName, "Elarion.slnx")))
                return directory.FullName;
        }

        throw new InvalidOperationException("Could not find the repository root.");
    }
}
