using System.Text.Json;
using System.Text.RegularExpressions;
using AwesomeAssertions;
using Xunit;

namespace Elarion.Tests.Packaging;

/// <summary>
/// The table "Versions an application pins" (docs/reference/packages.mdx) tells an application the lowest version of a
/// shared dependency Elarion's packages run on. NuGet raises a lower pin of the application's to Elarion's version
/// without a warning, so a row that falls behind what the packages resolve misleads silently: every row must be at
/// least the highest version any package under src/ resolves for that dependency.
/// </summary>
public sealed partial class PinnedVersionsTableTests {
    [Fact]
    public void EveryRow_IsAtLeastTheVersionElarionsPackagesResolve() {
        var root = RepositoryRoot();
        var rows = ReadTable(Path.Combine(root, "docs", "reference", "packages.mdx"));
        rows.Should().NotBeEmpty();

        var resolved = ResolvedVersions(Path.Combine(root, "src"));
        resolved.Should().NotBeEmpty("the packages under src/ are restored before the tests run");

        var behind = new List<string>();
        foreach (var (package, atLeast) in rows) {
            if (resolved.TryGetValue(package, out var highest) && highest > atLeast)
                behind.Add($"{package}: the table says {atLeast}, Elarion's packages resolve {highest}");
        }

        behind.Should().BeEmpty("a row of the table must name at least the version Elarion's packages run on");
    }

    private static List<(string Package, PackageVersion AtLeast)> ReadTable(string path) {
        var lines = File.ReadAllLines(path);
        var start = Array.FindIndex(lines, line => line == "## Versions an application pins");
        start.Should().BeGreaterThan(-1, "packages.mdx has the section");

        var rows = new List<(string, PackageVersion)>();
        foreach (var line in lines.Skip(start + 1).TakeWhile(line => !line.StartsWith("## ", StringComparison.Ordinal))) {
            if (!line.StartsWith("| `", StringComparison.Ordinal)) continue;
            var cells = line.Split('|', StringSplitOptions.TrimEntries);
            var version = PackageVersion.Parse(cells[2]);
            foreach (Match name in PackageName().Matches(cells[1]))
                rows.Add((name.Groups[1].Value, version));
        }

        return rows;
    }

    /// <summary>The highest version of each package any project under <paramref name="src"/> resolves, from its restore output.</summary>
    private static Dictionary<string, PackageVersion> ResolvedVersions(string src) {
        var highest = new Dictionary<string, PackageVersion>(StringComparer.OrdinalIgnoreCase);
        foreach (var assets in Directory.EnumerateFiles(src, "project.assets.json", SearchOption.AllDirectories)) {
            using var document = JsonDocument.Parse(File.ReadAllText(assets));
            foreach (var library in document.RootElement.GetProperty("libraries").EnumerateObject()) {
                if (library.Value.GetProperty("type").GetString() != "package") continue;
                var slash = library.Name.IndexOf('/', StringComparison.Ordinal);
                var name = library.Name[..slash];
                var version = PackageVersion.Parse(library.Name[(slash + 1)..]);
                if (!highest.TryGetValue(name, out var known) || version > known) highest[name] = version;
            }
        }

        return highest;
    }

    /// <summary>A NuGet version, compared by its numbers, a prerelease below its release.</summary>
    private sealed record PackageVersion(Version Numbers, string? Prerelease, string Text) : IComparable<PackageVersion> {
        public static PackageVersion Parse(string text) {
            var core = text.Split('+')[0];
            var dash = core.IndexOf('-', StringComparison.Ordinal);
            var numbers = Version.Parse(dash < 0 ? core : core[..dash]);
            return new PackageVersion(numbers, dash < 0 ? null : core[(dash + 1)..], text);
        }

        public int CompareTo(PackageVersion? other) {
            if (other is null) return 1;
            var byNumbers = Numbers.CompareTo(other.Numbers);
            if (byNumbers != 0) return byNumbers;
            if (Prerelease is null) return other.Prerelease is null ? 0 : 1;
            return other.Prerelease is null ? -1 : string.CompareOrdinal(Prerelease, other.Prerelease);
        }

        public static bool operator >(PackageVersion left, PackageVersion right) => left.CompareTo(right) > 0;
        public static bool operator <(PackageVersion left, PackageVersion right) => left.CompareTo(right) < 0;

        public override string ToString() => Text;
    }

    private static string RepositoryRoot() {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent) {
            if (File.Exists(Path.Combine(directory.FullName, "Elarion.slnx"))) return directory.FullName;
        }

        throw new InvalidOperationException("Could not find the repository root.");
    }

    // A package id in backticks: dotted segments, no leading dot.
    [GeneratedRegex(@"`([A-Za-z][A-Za-z0-9]*(?:\.[A-Za-z0-9]+)+)`")]
    private static partial Regex PackageName();
}
