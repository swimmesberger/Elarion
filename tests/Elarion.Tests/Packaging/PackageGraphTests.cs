using System.Xml.Linq;
using AwesomeAssertions;
using Xunit;

namespace Elarion.Tests.Packaging;

/// <summary>
/// ADR-0305 and spec 0154, FR-005, FR-006 and FR-011, on the project files of <c>src/</c>: what each package brings from outside, which
/// packages the core may reference, and that nothing for tests reaches an application.
/// </summary>
public sealed class PackageGraphTests {
    private const string AspNetCore = "ASP.NET Core";

    /// <summary>
    /// What each package brings from outside itself, through its own project or another package of <c>src/</c>. A dependency is the reason to split a
    /// package (ADR-0305, point 3), so a new entry is a decision. A package that is not here brings nothing. The building blocks of
    /// every host (<c>Microsoft.Extensions.*</c> for dependency injection, configuration, logging and hosting) are left out.
    /// </summary>
    private static readonly Dictionary<string, string[]> Brings = new(StringComparer.Ordinal) {
        ["Elarion.Actors.PostgreSql"] = ["Npgsql"],
        ["Elarion.Agents"] = ["AGUI.Abstractions", "Microsoft.Extensions.Validation"],
        ["Elarion.Agents.Copilot"] = ["AGUI.Abstractions", "Microsoft.Copilot.SDK", "Microsoft.Extensions.Validation"],
        ["Elarion.AppPasswords"] = ["Npgsql"],
        ["Elarion.AppPasswords.AspNetCore"] = [AspNetCore, "Npgsql"],
        ["Elarion.AspNetCore"] = [AspNetCore],
        ["Elarion.AspNetCore.Identity"] = [AspNetCore, "Microsoft.AspNetCore.Identity.EntityFrameworkCore"],
        ["Elarion.AspNetCore.Mcp"] = [AspNetCore, "ModelContextProtocol.AspNetCore"],
        ["Elarion.AspNetCore.OpenApi"] = [AspNetCore, "Microsoft.AspNetCore.OpenApi", "Microsoft.OpenApi"],
        ["Elarion.AspNetCore.ProxyIdentity"] = [AspNetCore, "Microsoft.AspNetCore.Authentication.JwtBearer", "Microsoft.Bcl.Cryptography"],
        ["Elarion.AspNetCore.WebUi"] = [AspNetCore],
        ["Elarion.Auditing.EntityFrameworkCore"] = ["Microsoft.EntityFrameworkCore.Relational"],
        ["Elarion.Authorization.EntityFrameworkCore"] = ["Microsoft.EntityFrameworkCore.Relational"],
        ["Elarion.Blobs.AspNetCore"] = [AspNetCore],
        ["Elarion.Blobs.Azure"] = ["Azure.Storage.Blobs"],
        ["Elarion.Blobs.PostgreSql"] = ["Npgsql"],
        ["Elarion.Caching"] = ["Microsoft.Extensions.Caching.Hybrid"],
        ["Elarion.Caching.PostgreSql"] = ["Microsoft.Extensions.Caching.Hybrid", "Microsoft.Extensions.Caching.Postgres"],
        ["Elarion.ClientEvents.AspNetCore"] = [AspNetCore],
        ["Elarion.ClientEvents.PostgreSql"] = ["Npgsql"],
        ["Elarion.Connections.AspNetCore"] = [AspNetCore],
        ["Elarion.DataProtection"] = ["Microsoft.AspNetCore.DataProtection"],
        ["Elarion.Devices.AspNetCore"] = [AspNetCore],
        ["Elarion.Devices.Updates"] = ["Npgsql"],
        ["Elarion.EntityFrameworkCore"] = ["Microsoft.EntityFrameworkCore", "Microsoft.EntityFrameworkCore.Relational"],
        ["Elarion.EntityFrameworkCore.BulkOperations"] = ["Npgsql.EntityFrameworkCore.PostgreSQL"],
        ["Elarion.EntityFrameworkCore.Design"] = ["Microsoft.EntityFrameworkCore.Design", "Microsoft.EntityFrameworkCore.Relational"],
        ["Elarion.EntityFrameworkCore.Identity"] = ["Microsoft.AspNetCore.Identity.EntityFrameworkCore"],
        ["Elarion.EntityFrameworkCore.UnitOfWork"] = ["Microsoft.EntityFrameworkCore.Relational"],
        ["Elarion.FeatureFlags.FeatureManagement"] = ["OpenFeature", "OpenFeature.Contrib.Provider.FeatureManagement", "OpenFeature.Hosting"],
        ["Elarion.FeatureFlags.OpenFeature"] = ["OpenFeature"],
        ["Elarion.Grpc"] = ["Grpc.Core.Api"],
        ["Elarion.Grpc.AspNetCore"] = [AspNetCore, "Grpc.AspNetCore.Server", "Grpc.Core.Api"],
        ["Elarion.Identity"] = ["Microsoft.Extensions.Identity.Stores"],
        ["Elarion.Messaging.InMemory"] = ["Microsoft.EntityFrameworkCore.Relational"],
        ["Elarion.Migrations.EntityFrameworkCore"] = ["Microsoft.EntityFrameworkCore.Relational"],
        ["Elarion.RateLimiting"] = ["System.Threading.RateLimiting"],
        ["Elarion.Resilience"] = ["Microsoft.Extensions.Resilience"],
        ["Elarion.Settings.DataProtection"] = ["Microsoft.AspNetCore.DataProtection"],
        ["Elarion.Settings.PostgreSql"] = ["Npgsql"],
        ["Elarion.Spreadsheets"] = ["Sylvan.Data.Excel"],
        ["Elarion.Sql.PostgreSql"] = ["Npgsql"],
        ["Elarion.Sql.Sqlite"] = ["Microsoft.Data.Sqlite", "SQLitePCLRaw.bundle_e_sqlite3"],
        ["Elarion.Testing"] = ["Microsoft.Extensions.TimeProvider.Testing"],
        ["Elarion.Testing.AspNetCore"] = [AspNetCore, "Microsoft.AspNetCore.TestHost", "Microsoft.Extensions.TimeProvider.Testing"],
        ["Elarion.Testing.PostgreSql"] = ["Microsoft.Extensions.TimeProvider.Testing", "Npgsql", "Testcontainers.PostgreSql"],
        ["Elarion.Validation"] = ["Microsoft.Extensions.Validation"],
        ["Elarion.WebDav"] = ["Npgsql"],
        ["Elarion.WebDav.AspNetCore"] = [AspNetCore, "Npgsql"],
        ["Elarion.WebPush.AspNetCore"] = [AspNetCore],
        ["Elarion.WebhookReceivers.AspNetCore"] = [AspNetCore, "Npgsql"],
        ["Elarion.Webhooks"] = ["Npgsql"]
    };

    [Fact]
    public void Spec0154_FR005_EachPackage_BringsWhatIsWrittenDown_AndNothingElse() {
        var projects = Projects();
        var actual = projects.Values.Where(static project => project.IsPackage)
            .Select(project => (project.Name, Brought: BroughtBy(project, projects)))
            .Where(static package => package.Brought.Length > 0)
            .Select(static package => $"{package.Name}: {string.Join(", ", package.Brought)}");

        actual.Should().BeEquivalentTo(Brings.Select(static package =>
            $"{package.Key}: {string.Join(", ", package.Value.Order(StringComparer.Ordinal))}"));
    }

    [Fact]
    public void Spec0154_FR006_TheCore_ReferencesTheContractsAlone_AndTheSqlTierStandsWithoutIt() {
        var projects = Projects();

        Reached(projects["Elarion"], projects).Should().BeEquivalentTo("Elarion.Abstractions");
        Reached(projects["Elarion.Sql"], projects).Should().BeEquivalentTo("Elarion.Abstractions");
        Reached(projects["Elarion.Abstractions"], projects).Should().BeEmpty();
        Reached(projects["Elarion.Devices.Client"], projects).Should().BeEquivalentTo("Elarion.Abstractions");
    }

    [Fact]
    public void Spec0154_FR011_NoPackage_ReferencesOneForTests() {
        var projects = Projects();

        projects.Values.Where(static project => project.IsPackage && !IsForTests(project.Name))
            .Where(project => Reached(project, projects).Any(IsForTests))
            .Select(static project => project.Name)
            .Should().BeEmpty();

        static bool IsForTests(string name) {
            return name == "Elarion.Testing" || name.StartsWith("Elarion.Testing.", StringComparison.Ordinal);
        }
    }

    private static string[] BroughtBy(Project project, IReadOnlyDictionary<string, Project> projects) {
        return [.. Reached(project, projects).Select(name => projects[name]).Prepend(project)
            .SelectMany(static reached => reached.Outside).Distinct().Order(StringComparer.Ordinal)];
    }

    private static HashSet<string> Reached(Project project, IReadOnlyDictionary<string, Project> projects) {
        var reached = new HashSet<string>(StringComparer.Ordinal);
        var open = new Queue<string>(project.References);
        while (open.TryDequeue(out var name)) {
            if (!reached.Add(name)) continue;
            foreach (var next in projects[name].References) open.Enqueue(next);
        }

        return reached;
    }

    private static Dictionary<string, Project> Projects() {
        return Directory.EnumerateDirectories(Path.Combine(RepositoryRoot(), "src"))
            .SelectMany(static directory => Directory.EnumerateFiles(directory, "*.csproj"))
            .Select(Read)
            .ToDictionary(static project => project.Name, StringComparer.Ordinal);
    }

    private static Project Read(string path) {
        var document = XDocument.Load(path);
        return new Project(
            Path.GetFileNameWithoutExtension(path),
            !document.Descendants("IsPackable").Any(static element => element.Value == "false"),
            [
                .. document.Descendants("ProjectReference")
                    .Where(static reference => Value(reference, "ReferenceOutputAssembly") is not "false")
                    .Select(static reference => Path.GetFileNameWithoutExtension(Value(reference, "Include")!.Replace('\\', '/')))
            ],
            [
                .. document.Descendants("PackageReference")
                    .Where(static reference => Value(reference, "PrivateAssets") is not ("all" or "All"))
                    .Select(static reference => Value(reference, "Include"))
                    .OfType<string>()
                    .Where(static name => !OfEveryHost.Contains(name)),
                .. document.Descendants("FrameworkReference").Select(static _ => AspNetCore)
            ]);

        static string? Value(XElement element, string name) {
            return element.Attribute(name)?.Value ?? element.Element(name)?.Value;
        }
    }

    private static readonly HashSet<string> OfEveryHost = new(StringComparer.Ordinal) {
        "Microsoft.Extensions.Configuration", "Microsoft.Extensions.Configuration.Binder", "Microsoft.Extensions.DependencyInjection",
        "Microsoft.Extensions.Logging", "Microsoft.Extensions.Http"
    };

    private static string RepositoryRoot() {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent) {
            if (File.Exists(Path.Combine(directory.FullName, "Elarion.slnx"))) return directory.FullName;
        }

        throw new InvalidOperationException("Could not find the repository root.");
    }

    private sealed record Project(string Name, bool IsPackage, string[] References, string[] Outside);
}
