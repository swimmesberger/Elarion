using System.ComponentModel.DataAnnotations;
using System.Reflection;
using System.Runtime.Loader;
using AwesomeAssertions;
using Elarion.Abstractions.Settings;
using Elarion.Generators;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Xunit;

namespace Elarion.Tests.Generators;

public sealed class SettingDefinitionGeneratorTests {
    private const string Source =
        """
        using Elarion.Abstractions.Settings;


        namespace Sample.App;

        public enum Mode { Off, On }

        public sealed record Smtp(string Host, int Port);

        [SettingDefinitions]
        public static partial class AppSettings
        {
            [Setting("app:title", Default = "Untitled", Pinnable = true, Description = "The title.")]
            public static partial SettingDefinition<string> Title { get; }

            [Setting("app:retries", Default = 3, FallbackConfigurationKey = "Deployment:Retries")]
            public static partial SettingDefinition<int> Retries { get; }

            [Setting("app:mode", Default = Mode.On)]
            public static partial SettingDefinition<Mode> ModeSetting { get; }

            [Setting("app:smtp", DefaultFactory = nameof(DefaultSmtp), Pinnable = true)]
            public static partial SettingDefinition<Smtp> SmtpSetting { get; }

            [Setting("app:apikey", Secret = true, Scopes = ["global", "user"])]
            public static partial SettingDefinition<string> ApiKey { get; }

            private static Smtp DefaultSmtp() => new("localhost", 25);
        }
        """;

    [Fact]
    public void GeneratedDefinitionsCompileAndCarryTheDeclaredMetadata() {
        var assembly = CompileAndLoad(Source);

        var all = (IReadOnlyList<SettingDefinition>)assembly.GetType("Sample.App.AppSettings")!
            .GetProperty("All")!.GetValue(null)!;
        var catalog = (IReadOnlyList<SettingDefinition>)assembly.GetType("GeneratorTests.ElarionSettingDefinitions")!
            .GetProperty("All")!.GetValue(null)!;

        all.Select(d => d.Key).Should().BeEquivalentTo(
            ["app:apikey", "app:mode", "app:retries", "app:smtp", "app:title"]);
        catalog.Select(d => d.Key).Should().Equal(all.Select(d => d.Key));

        var title = (SettingDefinition<string>)all.Single(d => d.Key == "app:title");
        title.Default.Should().Be("Untitled");
        title.IsPinnable.Should().BeTrue();
        title.IsSecret.Should().BeFalse();
        title.Description.Should().Be("The title.");
        title.Scopes.Should().Equal("global");

        ((SettingDefinition<int>)all.Single(d => d.Key == "app:retries")).Default.Should().Be(3);
        all.Single(d => d.Key == "app:retries").FallbackConfigurationKey.Should().Be("Deployment:Retries");
        title.FallbackConfigurationKey.Should().BeNull();
        all.Single(d => d.Key == "app:mode").HasDefault.Should().BeTrue();

        var smtp = all.Single(d => d.Key == "app:smtp");
        smtp.ValueType.Name.Should().Be("Smtp");
        smtp.HasDefault.Should().BeTrue();

        var apiKey = all.Single(d => d.Key == "app:apikey");
        apiKey.IsSecret.Should().BeTrue();
        apiKey.HasDefault.Should().BeFalse();
        apiKey.Scopes.Should().Equal("global", "user");
    }

    [Fact]
    public void OutputIsDeterministic() {
        var first = Run(Source).GeneratedTrees.Select(t => t.GetText().ToString()).OrderBy(t => t).ToArray();
        var second = Run(Source).GeneratedTrees.Select(t => t.GetText().ToString()).OrderBy(t => t).ToArray();

        second.Should().Equal(first);
    }

    [Theory]
    [InlineData("""[Setting("a:b")] public static partial SettingDefinition<string> A { get; } [Setting("A:B")] public static partial SettingDefinition<string> B { get; }""", "ELSDEF004")]
    [InlineData("""[Setting("a::b")] public static partial SettingDefinition<string> A { get; }""", "ELSDEF003")]
    [InlineData("""[Setting(" a")] public static partial SettingDefinition<string> A { get; }""", "ELSDEF003")]
    [InlineData("""[Setting("a", Secret = true, Default = "x")] public static partial SettingDefinition<string> A { get; }""", "ELSDEF005")]
    [InlineData("""[Setting("a", Pinnable = true, Scopes = ["user"])] public static partial SettingDefinition<string> A { get; }""", "ELSDEF006")]
    [InlineData("""[Setting("a", Default = "x")] public static partial SettingDefinition<int> A { get; }""", "ELSDEF007")]
    [InlineData("""[Setting("a", DefaultFactory = "Missing")] public static partial SettingDefinition<int> A { get; }""", "ELSDEF007")]
    [InlineData("""[Setting("a", Default = 1, DefaultFactory = "M")] public static partial SettingDefinition<int> A { get; } static int M() => 1;""", "ELSDEF007")]
    [InlineData("""[Setting("a", FallbackConfigurationKey = " ")] public static partial SettingDefinition<string> A { get; }""", "ELSDEF008")]
    [InlineData("""[Setting("a", FallbackConfigurationKey = "X:", Scopes = ["global"])] public static partial SettingDefinition<string> A { get; }""", "ELSDEF008")]
    [InlineData("""[Setting("a", FallbackConfigurationKey = "X", Scopes = ["user"])] public static partial SettingDefinition<string> A { get; }""", "ELSDEF008")]
    [InlineData("""[Setting("a", Default = 21)] [System.ComponentModel.DataAnnotations.Range(0, 20)] public static partial SettingDefinition<int> A { get; }""", "ELSDEF009")]
    [InlineData("""[Setting("a", Default = 20)] [System.ComponentModel.DataAnnotations.Range(0, 20, MaximumIsExclusive = true)] public static partial SettingDefinition<int> A { get; }""", "ELSDEF009")]
    [InlineData("""[Setting("a", Default = 0.5)] [System.ComponentModel.DataAnnotations.Range(1, 2)] public static partial SettingDefinition<double> A { get; }""", "ELSDEF009")]
    [InlineData("""[Setting("a", Default = "abcd")] [System.ComponentModel.DataAnnotations.StringLength(3)] public static partial SettingDefinition<string> A { get; }""", "ELSDEF009")]
    [InlineData("""[Setting("a", Default = "a")] [System.ComponentModel.DataAnnotations.Length(2, 3)] public static partial SettingDefinition<string> A { get; }""", "ELSDEF009")]
    [InlineData("""[Setting("a", Default = " ")] [System.ComponentModel.DataAnnotations.Required] public static partial SettingDefinition<string> A { get; }""", "ELSDEF009")]
    [InlineData("""[Setting("a", Default = 3)] [System.ComponentModel.DataAnnotations.AllowedValues(1, 2)] public static partial SettingDefinition<int> A { get; }""", "ELSDEF009")]
    [InlineData("""[Setting("a")] public static SettingDefinition<string> A { get; } = null!;""", "ELSDEF002")]
    [InlineData("""[Setting("a")] public static partial string A { get; }""", "ELSDEF002")]
    public void InvalidDeclarations_ReportDiagnostics(string members, string id) {
        var result = Run($$"""
            using Elarion.Abstractions.Settings;
            namespace T;
            [SettingDefinitions] public static partial class S { {{members}} }
            """);

        result.Diagnostics.Should().Contain(d => d.Id == id && d.Severity == DiagnosticSeverity.Error);
    }

    [Theory]
    [InlineData("""[Setting("a", Default = 20)] [System.ComponentModel.DataAnnotations.Range(0, 20)] public static partial SettingDefinition<int> A { get; }""")]
    [InlineData("""[Setting("a", Default = "abc")] [System.ComponentModel.DataAnnotations.StringLength(3)] public static partial SettingDefinition<string> A { get; }""")]
    [InlineData("""[Setting("a", Default = 2)] [System.ComponentModel.DataAnnotations.AllowedValues(1L, 2L)] public static partial SettingDefinition<long> A { get; }""")]
    [InlineData("""[Setting("a")] [System.ComponentModel.DataAnnotations.Range(1, 20)] public static partial SettingDefinition<int> A { get; }""")]
    public void ADefaultWithinTheLimits_AndNone_AreFine(string members) {
        Run($$"""
            using Elarion.Abstractions.Settings;
            namespace T;
            [SettingDefinitions] public static partial class S { {{members}} }
            """).Diagnostics.Should().BeEmpty();
    }

    [Fact]
    public void ADeclarationCarriesItsLimits_AndWhoMayChangeIt() {
        var assembly = CompileAndLoad(
            """
            using System.Collections.Generic;
            using System.ComponentModel.DataAnnotations;
            using Elarion.Abstractions.Settings;

            namespace Sample.App;

            public sealed record Smtp([property: Required] string Host, [property: Range(1, 65535)] int Port);
            public sealed record Free(string Name);

            [SettingDefinitions]
            public static partial class AppSettings
            {
                [Setting("app:retries", Default = 5)]
                [Range(0, 20, MaximumIsExclusive = true, ErrorMessage = "At most \"19\".")]
                public static partial SettingDefinition<int> Retries { get; }

                [Setting("app:sender", OperatorEditable = false)]
                [StringLength(80), RegularExpression("[^@]+@.+")]
                public static partial SettingDefinition<string?> Sender { get; }

                [Setting("app:smtp")]
                public static partial SettingDefinition<Smtp?> SmtpSetting { get; }

                [Setting("app:mirrors")]
                public static partial SettingDefinition<IReadOnlyList<Smtp>> Mirrors { get; }

                [Setting("app:free")]
                public static partial SettingDefinition<Free> FreeSetting { get; }
            }
            """);
        var all = ((IReadOnlyList<SettingDefinition>)assembly.GetType("Sample.App.AppSettings")!.GetProperty("All")!.GetValue(null)!)
            .ToDictionary(static definition => definition.Key);

        all["app:retries"].Limits.Should().ContainSingle().Which.Should().BeOfType<RangeAttribute>()
            .Which.Should().Match<RangeAttribute>(static range =>
                (int)range.Maximum == 20 && range.MaximumIsExclusive && range.ErrorMessage == "At most \"19\".");
        all["app:retries"].IsOperatorEditable.Should().BeTrue();
        all["app:retries"].IsNullable.Should().BeFalse();
        all["app:sender"].Limits.Select(static limit => limit.GetType().Name)
            .Should().BeEquivalentTo("StringLengthAttribute", "RegularExpressionAttribute");
        all["app:sender"].IsOperatorEditable.Should().BeFalse();
        all["app:sender"].IsNullable.Should().BeTrue();
        all["app:smtp"].LimitedRecord!.Name.Should().Be("Smtp");
        all["app:mirrors"].LimitedRecord!.Name.Should().Be("Smtp", "each item of a list has the limits of its record");
        all["app:free"].LimitedRecord.Should().BeNull();
    }

    [Fact]
    public void NonStaticOrNonPartialContainer_ReportsElsdef001() {
        var result = Run(
            """
            using Elarion.Abstractions.Settings;
            namespace T;
            [SettingDefinitions] public class S { }
            """);

        result.Diagnostics.Should().Contain(d => d.Id == "ELSDEF001");
    }

    [Fact]
    public void TheAggregate_IsEmittedWithoutATrigger() {
        var result = Run(
            """
            using Elarion.Abstractions.Settings;
            namespace T;
            [SettingDefinitions] public static partial class S {
                [Setting("a")] public static partial SettingDefinition<string> A { get; }
            }
            """);

        // Generation is on wherever the generator runs (ADR-0152).
        result.GeneratedTrees.Select(t => Path.GetFileName(t.FilePath)).Should()
            .Contain(f => f.StartsWith("ElarionSettingDefinitions"));
    }

    [Fact]
    public void ManifestPublishesTheContainerForCrossAssemblyAggregation() {
        var compilation = Compile(Source);
        GeneratorDriver driver = CSharpGeneratorDriver.Create(
            new SettingDefinitionGenerator().AsSourceGenerator(), new ElarionManifestGenerator().AsSourceGenerator());
        var text = driver.RunGenerators(compilation, TestContext.Current.CancellationToken).GetRunResult().GeneratedTrees
            .Single(t => Path.GetFileName(t.FilePath) == "ElarionManifest.g.cs").GetText(TestContext.Current.CancellationToken).ToString();

        text.Should().Contain("Elarion.Manifest.SettingContainer.v1").And.Contain("Sample.App.AppSettings");
    }

    [Fact]
    public void IrrelevantEditReusesOutputs() {
        GeneratorCacheAssert.ReusesOutputsAfterIrrelevantEdit(
            new SettingDefinitionGenerator(), Source, "SettingContainers", "SettingContainersWithModule", "SettingContainersCollected");
    }

    [Fact]
    public void UnrelatedFileEditDoesNotRerunDiscovery() {
        GeneratorCacheAssert.ReusesDiscoveryAfterUnrelatedFileEdit(
            new SettingDefinitionGenerator(), Source, "SettingContainers");
    }

    [Fact]
    public void ManifestGeneratorStaysCachedForSettingContainers() {
        GeneratorCacheAssert.ReusesOutputsAfterIrrelevantEdit(
            new ElarionManifestGenerator(), Source, "ManifestSettingContainers");
    }

    [Fact]
    public void AModulesInternalContainer_IsRegisteredByTheModule() {
        // Spec 0057: the container stays internal, and the module's generated services register its definitions.
        var assembly = CompileAndLoad(
            """
            using Elarion.Abstractions.Settings;

            namespace Sample.Billing;

            [Elarion.Abstractions.Modules.AppModule("Billing")]
            public static partial class BillingModule;

            [SettingDefinitions]
            internal static partial class BillingSettings
            {
                [Setting("billing:currency", Default = "EUR")]
                public static partial SettingDefinition<string> Currency { get; }
            }
            """,
            new ModuleDefaultServicesGenerator());
        var services = new Microsoft.Extensions.DependencyInjection.ServiceCollection();

        assembly.GetType("Sample.Billing.BillingModuleElarionModuleServices")!
            .GetMethod("ConfigureDefaultServices")!.Invoke(null, [services]);

        var registered = services.Select(static d => d.ImplementationInstance).OfType<ModuleSettingDefinitions>().Single();
        registered.Module.Should().Be("Billing");
        registered.Definitions.Should().ContainSingle().Which.Should().BeEquivalentTo(new { Key = "billing:currency", Module = "Billing" },
            "a host's catalog holds the settings of a module that is switched off as well, and tells them apart by it");
    }

    [Fact]
    public void AContainerUnderNoModule_IsLeftToTheHost() {
        var result = Run(Source);

        result.GeneratedTrees.Should().NotContain(static t => t.GetText(default).ToString().Contains("Module = "));
        result.GeneratedTrees.Should().NotContain(static t => t.FilePath.EndsWith("SettingDefinitions.g.cs")
            && t.FilePath.Contains("ElarionModuleServices"));
    }

    private static CSharpCompilation Compile(string source) {
        var parse = new CSharpParseOptions(LanguageVersion.Preview);
        return CSharpCompilation.Create(
            "GeneratorTests",
            [CSharpSyntaxTree.ParseText(source, parse)],
            References(),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
    }

    private static GeneratorDriverRunResult Run(string source) {
        GeneratorDriver driver = CSharpGeneratorDriver.Create(
            [new SettingDefinitionGenerator().AsSourceGenerator()],
            parseOptions: new CSharpParseOptions(LanguageVersion.Preview));
        return driver.RunGenerators(Compile(source), TestContext.Current.CancellationToken).GetRunResult();
    }

    private static Assembly CompileAndLoad(string source, params IIncrementalGenerator[] others) {
        var ct = TestContext.Current.CancellationToken;
        GeneratorDriver driver = CSharpGeneratorDriver.Create(
            [new SettingDefinitionGenerator().AsSourceGenerator(), .. others.Select(static g => g.AsSourceGenerator())],
            parseOptions: new CSharpParseOptions(LanguageVersion.Preview));
        driver.RunGeneratorsAndUpdateCompilation(Compile(source), out var output, out var generatorDiagnostics, ct);

        generatorDiagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).Should().BeEmpty();
        output.GetDiagnostics(ct).Where(d => d.Severity == DiagnosticSeverity.Error).Should().BeEmpty();

        using var stream = new MemoryStream();
        output.Emit(stream, cancellationToken: ct).Success.Should().BeTrue();
        stream.Position = 0;
        // A context per compilation: two tests compile assemblies of the same name.
        return new AssemblyLoadContext(null, isCollectible: true).LoadFromStream(stream);
    }

    private static IReadOnlyList<MetadataReference> References() {
        var tpa = (string?)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES");
        tpa.Should().NotBeNull();
        return tpa!.Split(Path.PathSeparator).Select(p => (MetadataReference)SharedMetadataReferences.FromFile(p))
            .ToArray();
    }
}
