using AwesomeAssertions;
using Elarion.Generators;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Xunit;

namespace Elarion.Tests.Generators;

/// <summary>
/// Permission sets (spec 0064, ADR-0217): a module bundles its permissions per task with <c>[PermissionSet]</c>; the
/// catalog generator checks the sets against the module's permissions, registers them in the runtime catalog and emits
/// <c>ElarionPermissionSets</c>, across referenced module assemblies through the manifest.
/// </summary>
public sealed class PermissionSetGeneratorTests {
    private const string Preamble =
        """
        using System;
        using Elarion.Abstractions;
        using Elarion.Abstractions.Authorization;
        using Elarion.Abstractions.Modules;

        """;

    private static string Module(string sets, string body = "") {
        return Preamble +
               $$"""

                 namespace Sample.TimeTracking {
                     [AppModule("TimeTracking")]
                     {{sets}}
                     public static partial class TimeTrackingModule { }

                     [RequirePermission("timeTracking", "book")]
                     public sealed class Book { }

                     [RequirePermission("timeTracking", "listEntries")]
                     public sealed class ListEntries { }

                     [DeclarePermission("timeTracking", "planTasks")]
                     public sealed class TaskRules { }
                     {{body}}
                 }
                 """;
    }

    private const string ValidSets =
        """
        [PermissionSet("bookTime", "Book time", Description = "Book time and see your entries.",
            Permissions = ["timeTracking.book", "timeTracking.listEntries"])]
        [PermissionSet("planTasks", "Plan tasks", Permissions = ["timeTracking.planTasks", "timeTracking.listEntries"])]
        """;

    [Fact]
    public void ASet_JoinsItsModulesCatalogEntry_WithItsIdLabelDescriptionAndSortedPermissions() {
        var result = Run(Module(ValidSets));

        result.Diagnostics.Should().BeEmpty();
        var extensions = Generated(result, "TimeTrackingPermissionCatalogExtensions.g.cs");
        extensions.Should().Contain(
            "new global::Elarion.Abstractions.Authorization.PermissionSetEntry { Id = \"timeTracking:bookTime\", Module = \"TimeTracking\", Name = \"bookTime\", Label = \"Book time\", Description = \"Book time and see your entries.\", Permissions = new string[] { \"timeTracking.book\", \"timeTracking.listEntries\" } },");
        extensions.Should().Contain(
            "new global::Elarion.Abstractions.Authorization.PermissionSetEntry { Id = \"timeTracking:planTasks\", Module = \"TimeTracking\", Name = \"planTasks\", Label = \"Plan tasks\", Description = null, Permissions = new string[] { \"timeTracking.listEntries\", \"timeTracking.planTasks\" } },");
    }

    [Fact]
    public void TheSets_AreTypedConstantsOfElarionPermissionSets() {
        var sets = Generated(Run(Module(ValidSets)), "ElarionPermissionSets.g.cs");

        sets.Should().Contain("public static partial class ElarionPermissionSets");
        sets.Should().Contain("public static class TimeTracking");
        sets.Should().Contain("public const string BookTime = \"timeTracking:bookTime\";");
        sets.Should().Contain("public const string PlanTasks = \"timeTracking:planTasks\";");
        sets.Should().Contain(
            "All { get; } = new string[] { \"timeTracking:bookTime\", \"timeTracking:planTasks\" };");
    }

    [Fact]
    public void AnAssemblyWithoutSets_GetsNoElarionPermissionSets() {
        Run(Module("")).GeneratedTrees
            .Should().NotContain(tree => tree.FilePath.EndsWith("ElarionPermissionSets.g.cs", StringComparison.Ordinal));
    }

    [Fact]
    public void ASetOfAReferencedModuleAssembly_IsATypedConstantInTheHost() {
        var module = Compile("Sample.TimeTracking", Module(ValidSets), withManifest: true);
        var host = Run(
            Preamble + "namespace Sample.Host { public static class Grants { } }", [module]);

        var sets = Generated(host, "ElarionPermissionSets.g.cs");
        sets.Should().Contain("public const string BookTime = \"timeTracking:bookTime\";");
        sets.Should().Contain("public const string PlanTasks = \"timeTracking:planTasks\";");
    }

    [Fact]
    public void ASetListingAPermissionItsModuleDoesNotDeclare_IsELAUTH012() {
        var result = Run(Module(
            """
            [PermissionSet("bookTime", "Book time",
                Permissions = ["timeTracking.book", "timeTracking.listEntries", "timeTracking.planTasks", "invoices.create"])]
            """));

        result.Diagnostics.Should().ContainSingle(d => d.Id == "ELAUTH012")
            .Which.GetMessage().Should().Contain("'timeTracking:bookTime' lists 'invoices.create'");
        Generated(result, "TimeTrackingPermissionCatalogExtensions.g.cs")
            .Should().NotContain("PermissionSetEntry", "an invalid set is not registered");
    }

    [Theory]
    [InlineData("""[PermissionSet("BookTime", "Book time", Permissions = ["timeTracking.book"])]""", "camel-case")]
    [InlineData("""[PermissionSet("book-time", "Book time", Permissions = ["timeTracking.book"])]""", "camel-case")]
    [InlineData("""[PermissionSet("bookTime", "Book time")]""", "lists no permission")]
    [InlineData(
        """
        [PermissionSet("bookTime", "Book time", Permissions = ["timeTracking.book"])]
        [PermissionSet("bookTime", "Book more", Permissions = ["timeTracking.listEntries"])]
        """, "another set named 'bookTime'")]
    public void AnInvalidNameAnEmptySetOrADuplicateName_IsELAUTH013(string sets, string reason) {
        var result = Run(Module(sets));

        result.Diagnostics.Where(d => d.Id == "ELAUTH013")
            .Should().ContainSingle().Which.GetMessage().Should().Contain(reason);
    }

    [Fact]
    public void ASetOnATypeThatDeclaresNoModule_IsELAUTH013() {
        var result = Run(Module(ValidSets,
            """
            [PermissionSet("audit", "Audit", Permissions = ["timeTracking.book"])]
            public sealed class NotAModule { }
            """));

        result.Diagnostics.Should().ContainSingle(d => d.Id == "ELAUTH013")
            .Which.GetMessage().Should().Contain("declares no module");
    }

    [Fact]
    public void APermissionInNoSetOfAModuleWithSets_IsTheWarningELAUTH014() {
        var result = Run(Module(
            """[PermissionSet("bookTime", "Book time", Permissions = ["timeTracking.book", "timeTracking.listEntries"])]"""));

        var warning = result.Diagnostics.Should().ContainSingle(d => d.Id == "ELAUTH014").Which;
        warning.Severity.Should().Be(DiagnosticSeverity.Warning);
        warning.GetMessage().Should().Contain("'timeTracking.planTasks' of module 'TimeTracking'");
    }

    [Fact]
    public void AModuleWithoutSets_IsNotWarnedAboutPermissionsInNoSet() {
        Run(Module("")).Diagnostics.Should().NotContain(d => d.Id == "ELAUTH014");
    }

    [Fact]
    public void AHandlerInAModuleThatRequiresARole_IsTheWarningELAUTH015_AndHostCodeIsNot() {
        var result = Run(Module(ValidSets,
            """
            [RequireRole("admin")]
            public sealed class Purge { }
            """) +
            """

            namespace Sample.Host {
                [Elarion.Abstractions.Authorization.RequireRole("admin")]
                public sealed class HostOnly { }
            }
            """);

        var warning = result.Diagnostics.Should().ContainSingle(d => d.Id == "ELAUTH015").Which;
        warning.Severity.Should().Be(DiagnosticSeverity.Warning);
        warning.GetMessage().Should().Contain("Sample.TimeTracking.Purge").And.Contain("'admin'");
    }

    [Fact]
    public void APermissionWithAColon_IsELAUTH016() {
        var result = Run(Module("",
            """
            [RequirePermission("timeTracking", "book:all")]
            public sealed class BookAll { }
            """));

        result.Diagnostics.Should().ContainSingle(d => d.Id == "ELAUTH016")
            .Which.GetMessage().Should().Contain("'timeTracking.book:all'");
    }

    private static GeneratorDriverRunResult Run(string source, IReadOnlyList<MetadataReference>? references = null) {
        var ct = TestContext.Current.CancellationToken;
        var compilation = CSharpCompilation.Create(
            "PermissionSetGeneratorTests",
            [CSharpSyntaxTree.ParseText(source, new CSharpParseOptions(LanguageVersion.Preview), cancellationToken: ct)],
            [.. CreateMetadataReferences(), .. references ?? []],
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        GeneratorDriver driver = CSharpGeneratorDriver.Create(new PermissionCatalogGenerator());
        return driver.RunGenerators(compilation, ct).GetRunResult();
    }

    // A module assembly as a host references it: compiled with its manifest, so its sets travel as assembly metadata.
    private static MetadataReference Compile(string assemblyName, string source, bool withManifest) {
        var ct = TestContext.Current.CancellationToken;
        var parseOptions = new CSharpParseOptions(LanguageVersion.Preview);
        var compilation = CSharpCompilation.Create(
            assemblyName,
            [CSharpSyntaxTree.ParseText(source, parseOptions, cancellationToken: ct)],
            CreateMetadataReferences(),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        if (withManifest) {
            GeneratorDriver driver = CSharpGeneratorDriver.Create(
                [new ElarionManifestGenerator().AsSourceGenerator()], parseOptions: parseOptions);
            driver.RunGeneratorsAndUpdateCompilation(compilation, out var output, out _, ct);
            compilation = (CSharpCompilation)output;
        }

        return compilation.ToMetadataReference();
    }

    private static string Generated(GeneratorDriverRunResult result, string fileName) {
        return result.GeneratedTrees
            .Single(tree => string.Equals(Path.GetFileName(tree.FilePath), fileName, StringComparison.Ordinal))
            .GetText()
            .ToString();
    }

    private static IReadOnlyList<MetadataReference> CreateMetadataReferences() {
        var trustedPlatformAssemblies = (string?)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES");
        trustedPlatformAssemblies.Should().NotBeNull();
        // Elarion.Jobs ships the module Jobs (spec 0082), and Elarion.Workflows a part of it (spec 0083), whose permissions
        // and sets a compilation that references them aggregates, and so do the test suite's own fixture modules; the
        // tests' modules are the only ones of their compilation. Elarion.Mail and Elarion.Webhooks ship a module each as well.
        return trustedPlatformAssemblies!
            .Split(Path.PathSeparator)
            .Where(static path =>
                Path.GetFileName(path) is not ("Elarion.Jobs.dll" or "Elarion.Workflows.dll" or "Elarion.Devices.dll" or "Elarion.Devices.Updates.dll"
                    or "Elarion.Mail.dll" or "Elarion.Webhooks.dll" or "Elarion.Tests.Fixtures.dll"))
            .Select(path => SharedMetadataReferences.FromFile(path))
            .ToArray();
    }
}
