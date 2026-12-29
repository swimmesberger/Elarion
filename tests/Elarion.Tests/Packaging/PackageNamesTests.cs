using System.Text.RegularExpressions;
using AwesomeAssertions;
using Xunit;

namespace Elarion.Tests.Packaging;

/// <summary>
/// Spec 0154, FR-009: a sentence that tells somebody to reference a package names one that exists. It reads the sources, so a refusal, a
/// diagnostic, the documentation of a member and a command on a published page are all held to it.
/// </summary>
public sealed partial class PackageNamesTests {
    [Fact]
    public void Spec0154_FR009_ASentenceThatNamesAPackage_NamesAProjectOfSrc() {
        var root = RepositoryRoot();
        var packages = Directory.EnumerateDirectories(Path.Combine(root, "src"))
            .SelectMany(static directory => Directory.EnumerateFiles(directory, "*.csproj"))
            .Select(static path => Path.GetFileNameWithoutExtension(path))
            .ToHashSet(StringComparer.Ordinal);

        var named = Files(root, "src", ".cs").SelectMany(path => Named(root, path, Sentence()))
            .Concat(Files(root, "docs", ".mdx").SelectMany(path => Named(root, path, Instruction())))
            .Concat(Files(root, "samples", ".csproj").SelectMany(path => Named(root, path, Instruction())))
            .ToArray();

        named.Length.Should().BeGreaterThan(100, "the sources name packages, and the pattern still finds them");
        named.Where(name => !packages.Contains(name.Package)).Select(static name => $"{name.Where}: {name.Package}").Should().BeEmpty();
    }

    private static IEnumerable<(string Where, string Package)> Named(string root, string path, Regex pattern) {
        // A sentence of a string or a comment goes on in the next line.
        var text = LineJoin().Replace(File.ReadAllText(path), " ");
        return pattern.Matches(text).Select(match => (Path.GetRelativePath(root, path), match.Groups["package"].Value.TrimEnd('.')));
    }

    private static IEnumerable<string> Files(string root, string folder, string extension) {
        return Directory.EnumerateFiles(Path.Combine(root, folder), "*" + extension, SearchOption.AllDirectories)
            .Where(static path => !Skipped().IsMatch(path));
    }

    [GeneratedRegex("""\b[Rr]eferenc(?:e|es|ing) (?:the package |the |package )?(?:<c>|`)?(?<package>Elarion(?:\.[A-Z]\w*)*)(?=[\s,;:.<`")]|$)(?!</c> (?:type|member))""")]
    private static partial Regex Sentence();

    [GeneratedRegex("""(?:dotnet add package |<PackageReference Include=")(?<package>Elarion(?:\.[A-Z]\w*)*)""")]
    private static partial Regex Instruction();

    [GeneratedRegex("""\s*(?:"\s*\r?\n\s*\+\s*\$?"|\r?\n\s*///?)\s*""")]
    private static partial Regex LineJoin();

    [GeneratedRegex("""[\\/](?:bin|obj|node_modules)[\\/]""")]
    private static partial Regex Skipped();

    private static string RepositoryRoot() {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent) {
            if (File.Exists(Path.Combine(directory.FullName, "Elarion.slnx"))) return directory.FullName;
        }

        throw new InvalidOperationException("Could not find the repository root.");
    }
}
