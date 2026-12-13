using System.Text;
using Elarion.Hosting;
using Xunit;

namespace Acme.Module.Tests;

/// <summary>
/// The requirements test: what a host gives the module, its required ports and the providers of the capabilities its
/// handlers use, as the reference host's composition lists them, is the block between the markers under "What a host
/// gives it" in <c>README.md</c>. The host refuses to start without what the block lists. It needs no database: the
/// host is composed, not built.
/// </summary>
public sealed class RequirementsTests {
    private const string Start = "<!-- elarion:host-requirements -->";
    private const string End = "<!-- /elarion:host-requirements -->";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task TheReadme_ListsWhatAHostGivesTheModule() {
        var requirements = ElarionHostRequirements.Of(ReferenceHost.Compose("Host=unused").Services, "TemplateModule");
        var block = requirements.Count == 0
            ? "- Nothing beyond the database.\n"
            : string.Concat(requirements.Select(static r => $"- **{r.Service.Name}** ({r.Reason}): {r.Remedy}.\n"));
        var path = ReadmePath();
        // LF on every operating system, so two runs write the same bytes.
        var readme = (await File.ReadAllTextAsync(path, Ct)).ReplaceLineEndings("\n");

        var start = readme.IndexOf(Start + "\n", StringComparison.Ordinal);
        var end = readme.IndexOf(End, StringComparison.Ordinal);
        if (start < 0 || end < start)
            Assert.Fail($"{path} has no list of what a host gives the module: put {Start} and {End} on lines of their " +
                        "own under \"What a host gives it\", and the test writes the list between them.");

        var from = start + Start.Length + 1;
        if (readme[from..end] == block) return;

        await File.WriteAllTextAsync(path, readme[..from] + block + readme[end..], new UTF8Encoding(false), Ct);
        Assert.Fail($"{path} did not list what a host gives the module and is rewritten: commit it.");
    }

    // The test runs from the build output below the module's folder, the one that holds the solution and the README.
    private static string ReadmePath() {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent) {
            if (directory.EnumerateFiles("*.slnx").Any() && File.Exists(Path.Combine(directory.FullName, "README.md")))
                return Path.Combine(directory.FullName, "README.md");
        }

        throw new InvalidOperationException($"No README.md beside a solution above {AppContext.BaseDirectory}: the requirements test runs from the module's folder.");
    }
}
