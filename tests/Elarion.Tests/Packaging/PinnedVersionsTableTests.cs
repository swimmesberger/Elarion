using System.Text.Json;
using System.Text.RegularExpressions;
using AwesomeAssertions;
using Xunit;

namespace Elarion.Tests.Packaging;

/// <summary>
/// The table "Versions an application pins" (docs/reference/packages.mdx) tells an application the lowest version of a
/// shared dependency Elarion's packages run on. NuGet raises a lower pin of the application's to Elarion's version
/// without a warning, so a row that falls behind what the packages resolve misleads silently: every row must be at
/// least the highest version any package under src/ resolves for that dependency, and every dependency a packed
/// package passes on must have a row or a reason to have none.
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

    /// <summary>
    /// The dependencies the table leaves out on purpose, each with the reason. A dependency of a packed project must be
    /// in the table or here, so a new dependency an application may reference itself cannot slip past the table.
    /// </summary>
    private static readonly Dictionary<string, string> LeftOut = new(StringComparer.OrdinalIgnoreCase) {
        ["Microsoft.AspNetCore.Authentication.JwtBearer"] = ReleasedWithDotNet,
        ["Microsoft.AspNetCore.DataProtection"] = ReleasedWithDotNet,
        ["Microsoft.AspNetCore.OpenApi"] = ReleasedWithDotNet,
        ["Microsoft.Extensions.Caching.Hybrid"] = ReleasedWithDotNet,
        ["Microsoft.Extensions.Configuration"] = ReleasedWithDotNet,
        ["Microsoft.Extensions.Configuration.Binder"] = ReleasedWithDotNet,
        ["Microsoft.Extensions.DependencyInjection"] = ReleasedWithDotNet,
        ["Microsoft.Extensions.Http"] = ReleasedWithDotNet,
        ["Microsoft.Extensions.Resilience"] = ReleasedWithDotNet,
        ["Microsoft.Extensions.Validation"] = ReleasedWithDotNet,
        ["Microsoft.Extensions.Caching.Postgres"] = "used only inside Elarion.Caching.PostgreSql",
        ["OpenFeature.Contrib.Provider.FeatureManagement"] = "used only inside Elarion.FeatureFlags.FeatureManagement",
        ["Sylvan.Data.Excel"] = "used only inside Elarion.Spreadsheets",
    };

    private const string ReleasedWithDotNet =
        "released with .NET 11: Elarion asks for the first .NET 11 release, which the application's framework already is";

    [Fact]
    public void EveryDependency_IsInTheTableOrLeftOutOnPurpose() {
        var root = RepositoryRoot();
        var inTable = ReadTable(Path.Combine(root, "docs", "reference", "packages.mdx"))
            .Select(row => row.Package)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var dependencies = DirectDependencies(Path.Combine(root, "src"));
        dependencies.Should().NotBeEmpty("the packages under src/ are restored before the tests run");

        var missing = dependencies.Where(package => !inTable.Contains(package) && !LeftOut.ContainsKey(package)).Order().ToList();
        missing.Should().BeEmpty("a dependency of a packed project needs a row in the table, or a reason in LeftOut");

        var both = LeftOut.Keys.Where(inTable.Contains).ToList();
        both.Should().BeEmpty("a package is either in the table or left out, not both");

        var stale = LeftOut.Keys.Where(package => !dependencies.Contains(package)).ToList();
        stale.Should().BeEmpty("LeftOut lists only dependencies Elarion's packages still have");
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

    /// <summary>
    /// The packages the packed projects under <paramref name="src"/> reference directly and pass on to an application: no
    /// private assets, no Elarion package, no project that is not packed.
    /// </summary>
    private static HashSet<string> DirectDependencies(string src) {
        var dependencies = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var assets in Directory.EnumerateFiles(src, "project.assets.json", SearchOption.AllDirectories)) {
            using var document = JsonDocument.Parse(File.ReadAllText(assets));
            var project = document.RootElement.GetProperty("project");
            var projectPath = project.GetProperty("restore").GetProperty("projectPath").GetString()!;
            if (!File.Exists(projectPath) || File.ReadAllText(projectPath).Contains("<IsPackable>false</IsPackable>", StringComparison.Ordinal))
                continue;

            foreach (var framework in project.GetProperty("frameworks").EnumerateObject()) {
                if (!framework.Value.TryGetProperty("dependencies", out var references)) continue;
                foreach (var reference in references.EnumerateObject()) {
                    if (reference.Name.StartsWith("Elarion.", StringComparison.OrdinalIgnoreCase)) continue;
                    if (reference.Value.TryGetProperty("suppressParent", out var suppress) && suppress.GetString() == "All") continue;
                    dependencies.Add(reference.Name);
                }
            }
        }

        return dependencies;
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

    // A package id in backticks: one or more dotted segments (`Npgsql`, `Microsoft.Data.Sqlite`), no leading dot.
    [GeneratedRegex(@"`([A-Za-z][A-Za-z0-9_]*(?:\.[A-Za-z0-9_]+)*)`")]
    private static partial Regex PackageName();
}
