using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using AwesomeAssertions;
using Xunit;

namespace Elarion.Tests.Packaging;

/// <summary>
/// A host that uses no package of the EF Core adapter carries no EF Core (spec 0152, FR-011, SC-001): no package outside
/// the adapter references it, directly or through another assembly it brings.
/// </summary>
public sealed class HostWithoutEntityFrameworkTests {
    // The adapter (ADR-0303). tools/check_repo.py holds the same list for the project files.
    private static readonly HashSet<string> Adapter = new(StringComparer.Ordinal) {
        "Elarion.EntityFrameworkCore",
        "Elarion.EntityFrameworkCore.UnitOfWork",
        "Elarion.EntityFrameworkCore.BulkOperations",
        "Elarion.EntityFrameworkCore.Generators",
        "Elarion.Authorization.EntityFrameworkCore",
        "Elarion.Migrations.EntityFrameworkCore",
        // Until they are removed.
        "Elarion.EntityFrameworkCore.Identity",
        "Elarion.EntityFrameworkCore.Identity.Generators",
        "Elarion.AspNetCore.Identity",
        "Elarion.Auditing.EntityFrameworkCore",
        "Elarion.EntityFrameworkCore.Design",
    };

    [Fact]
    public void Spec0152_FR011_NoPackageOutsideTheAdapter_BringsEntityFrameworkCore() {
        var packages = Directory.EnumerateFiles(AppContext.BaseDirectory, "Elarion*.dll")
            .Select(path => Path.GetFileNameWithoutExtension(path)!)
            .Where(name => !name.StartsWith("Elarion.Tests", StringComparison.Ordinal) && !Adapter.Contains(name))
            .Order(StringComparer.Ordinal)
            .ToArray();
        packages.Should().Contain("Elarion.Messaging.InMemory").And.HaveCountGreaterThan(50);

        string.Join(Environment.NewLine, packages.Select(PathToEntityFramework).Where(path => path is not null))
            .Should().BeEmpty("a host without the adapter carries no EF Core");
    }

    // The references that lead from a package to EF Core, or null. An assembly the test host does not carry ends its branch.
    private static string? PathToEntityFramework(string package) {
        var seen = new HashSet<string>(StringComparer.Ordinal) { package };
        var open = new Queue<(string Assembly, string Path)>([(package, package)]);
        while (open.TryDequeue(out var next)) {
            foreach (var reference in ReferencesOf(next.Assembly)) {
                var path = $"{next.Path} -> {reference}";
                if (reference.StartsWith("Microsoft.EntityFrameworkCore", StringComparison.Ordinal))
                    return path;
                if (seen.Add(reference))
                    open.Enqueue((reference, path));
            }
        }

        return null;
    }

    private static IEnumerable<string> ReferencesOf(string assembly) {
        var file = Path.Combine(AppContext.BaseDirectory, assembly + ".dll");
        if (!File.Exists(file))
            return [];

        using var image = new PEReader(File.OpenRead(file));
        var metadata = image.GetMetadataReader();
        return [
            .. metadata.AssemblyReferences.Select(handle =>
                metadata.GetString(metadata.GetAssemblyReference(handle).Name))
        ];
    }
}
