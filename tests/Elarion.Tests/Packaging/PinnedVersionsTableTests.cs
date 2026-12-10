using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using AwesomeAssertions;
using Xunit;

namespace Elarion.Tests.Packaging;

/// <summary>
/// The table "Versions an application pins" (docs/reference/packages.mdx) tells an application the lowest version of a
/// shared dependency Elarion's packages run on. NuGet raises a lower pin of the application's to Elarion's version
/// without a warning, so a row that falls behind what the packages resolve misleads silently: every row must be at
/// least the highest version any package under src/ resolves for that dependency, and every package a packed package
/// brings, directly or through another package, must have a row, ship in the shared framework, or have a reason to
/// have none.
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
    /// The packages the table leaves out on purpose, each with the reason. A package Elarion's packages bring, directly
    /// or through another package, must be in the table, in the .NET 11 shared framework, or here.
    /// </summary>
    private static readonly Dictionary<string, string> LeftOut = new(StringComparer.OrdinalIgnoreCase) {
        ["Microsoft.Extensions.Caching.Postgres"] = "used only inside Elarion.Caching.PostgreSql",
        ["OpenFeature.Contrib.Provider.FeatureManagement"] = "used only inside Elarion.FeatureFlags.FeatureManagement",
        ["Sylvan.Data.Excel"] = "used only inside Elarion.Spreadsheets",
        ["SQLite"] = "the native SQLite library SQLitePCLRaw.bundle_e_sqlite3 carries",
        ["Microsoft.Bcl.TimeProvider"] = CompatibilityPackage,
        ["Microsoft.Bcl.AsyncInterfaces"] = CompatibilityPackage,
        ["System.Memory.Data"] = "carried by Azure.Core and System.ClientModel for their BinaryData type; an application gets it through them",
        ["Humanizer.Core"] = EfDesignTooling,
        ["Microsoft.Build.Framework"] = EfDesignTooling,
        ["Microsoft.CodeAnalysis.Analyzers"] = EfDesignTooling,
        ["Microsoft.CodeAnalysis.Common"] = EfDesignTooling,
        ["Microsoft.CodeAnalysis.CSharp"] = EfDesignTooling,
        ["Microsoft.CodeAnalysis.CSharp.Workspaces"] = EfDesignTooling,
        ["Microsoft.CodeAnalysis.Workspaces.Common"] = EfDesignTooling,
        ["Microsoft.CodeAnalysis.Workspaces.MSBuild"] = EfDesignTooling,
        ["Microsoft.Extensions.DependencyModel"] = EfDesignTooling,
        ["Microsoft.VisualStudio.SolutionPersistence"] = EfDesignTooling,
        ["Mono.TextTemplating"] = EfDesignTooling,
        ["Newtonsoft.Json"] = "brought by Microsoft.EntityFrameworkCore.Design into the startup project; a raise within 13.0 keeps the API",
        ["System.CodeDom"] = EfDesignTooling,
        ["System.Composition"] = EfDesignTooling,
        ["System.Composition.AttributedModel"] = EfDesignTooling,
        ["System.Composition.Convention"] = EfDesignTooling,
        ["System.Composition.Hosting"] = EfDesignTooling,
        ["System.Composition.Runtime"] = EfDesignTooling,
        ["System.Composition.TypedParts"] = EfDesignTooling,
        ["BouncyCastle.Cryptography"] = TestcontainersInside,
        ["Docker.DotNet.Enhanced"] = TestcontainersInside,
        ["Docker.DotNet.Enhanced.Handler.Abstractions"] = TestcontainersInside,
        ["Docker.DotNet.Enhanced.LegacyHttp"] = TestcontainersInside,
        ["Docker.DotNet.Enhanced.NativeHttp"] = TestcontainersInside,
        ["Docker.DotNet.Enhanced.NPipe"] = TestcontainersInside,
        ["Docker.DotNet.Enhanced.Unix"] = TestcontainersInside,
        ["Docker.DotNet.Enhanced.X509"] = TestcontainersInside,
        ["SharpZipLib"] = TestcontainersInside,
        ["SSH.NET"] = TestcontainersInside,
        ["Apache.Arrow"] = AzureStorageInside,
        ["Azure.Storage.Common"] = AzureStorageInside,
        ["System.IO.Hashing"] = AzureStorageInside,
        ["System.Security.Cryptography.ProtectedData"] = AzureStorageInside,
    };

    private const string EfDesignTooling =
        "design-time tooling of Microsoft.EntityFrameworkCore.Design, which an application references as a development dependency";

    private const string TestcontainersInside = "Testcontainers' own Docker client, only in a test project";

    private const string AzureStorageInside = "used by the Azure Storage SDK inside Elarion.Blobs.Azure";

    private const string CompatibilityPackage = "a compatibility package: on .NET 11 its types come from the framework";

    [Fact]
    public void EveryPackageElarionBrings_IsInTheTableTheSharedFrameworkOrLeftOutOnPurpose() {
        var root = RepositoryRoot();
        var inTable = ReadTable(Path.Combine(root, "docs", "reference", "packages.mdx"))
            .Select(row => row.Package)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var brought = BroughtPackages(Path.Combine(root, "src"));
        brought.Should().NotBeEmpty("the packages under src/ are restored before the tests run");
        var shared = SharedFrameworkAssemblies();

        var missing = brought
            .Where(package => !inTable.Contains(package) && !shared.Contains(package) && !LeftOut.ContainsKey(package))
            .Order()
            .ToList();
        missing.Should().BeEmpty("a package Elarion's packages bring needs a row in the table, or a reason in LeftOut");

        var both = LeftOut.Keys.Where(package => inTable.Contains(package) || shared.Contains(package)).ToList();
        both.Should().BeEmpty("a package left out is neither in the table nor in the shared framework");

        var stale = LeftOut.Keys.Where(package => !brought.Contains(package)).ToList();
        stale.Should().BeEmpty("LeftOut lists only packages Elarion's packages still bring");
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
    /// The packages the packed projects under <paramref name="src"/> pass on to an application: each direct reference
    /// that is not private and not an Elarion package, and every package it brings in turn.
    /// </summary>
    private static HashSet<string> BroughtPackages(string src) {
        var brought = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var assets in Directory.EnumerateFiles(src, "project.assets.json", SearchOption.AllDirectories)) {
            using var document = JsonDocument.Parse(File.ReadAllText(assets));
            var project = document.RootElement.GetProperty("project");
            var projectPath = project.GetProperty("restore").GetProperty("projectPath").GetString()!;
            if (!File.Exists(projectPath) || File.ReadAllText(projectPath).Contains("<IsPackable>false</IsPackable>", StringComparison.Ordinal))
                continue;

            var targets = document.RootElement.GetProperty("targets");
            foreach (var framework in project.GetProperty("frameworks").EnumerateObject()) {
                if (!framework.Value.TryGetProperty("dependencies", out var references)) continue;
                if (!targets.TryGetProperty(framework.Name, out var target)) continue;
                var libraries = target.EnumerateObject().ToDictionary(
                    library => library.Name[..library.Name.IndexOf('/', StringComparison.Ordinal)],
                    library => library.Value,
                    StringComparer.OrdinalIgnoreCase);

                var pending = new Stack<string>();
                foreach (var reference in references.EnumerateObject()) {
                    if (reference.Name.StartsWith("Elarion.", StringComparison.OrdinalIgnoreCase)) continue;
                    if (reference.Value.TryGetProperty("suppressParent", out var suppress) && suppress.GetString() == "All") continue;
                    pending.Push(reference.Name);
                }

                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                while (pending.TryPop(out var package)) {
                    if (!seen.Add(package) || !libraries.TryGetValue(package, out var library)) continue;
                    if (library.GetProperty("type").GetString() != "package") continue;
                    brought.Add(package);
                    if (!library.TryGetProperty("dependencies", out var dependencies)) continue;
                    foreach (var dependency in dependencies.EnumerateObject()) pending.Push(dependency.Name);
                }
            }
        }

        return brought;
    }

    /// <summary>The assembly names of the .NET and ASP.NET Core shared frameworks this test runs on.</summary>
    private static HashSet<string> SharedFrameworkAssemblies() {
        var aspNetCore = Path.GetDirectoryName(typeof(Microsoft.AspNetCore.Http.HttpContext).Assembly.Location)!;
        aspNetCore.Should().Contain("Microsoft.AspNetCore.App", "the test runs on the ASP.NET Core shared framework");
        return new[] { RuntimeEnvironment.GetRuntimeDirectory(), aspNetCore }
            .SelectMany(directory => Directory.EnumerateFiles(directory, "*.dll"))
            .Select(Path.GetFileNameWithoutExtension)
            .ToHashSet(StringComparer.OrdinalIgnoreCase)!;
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
