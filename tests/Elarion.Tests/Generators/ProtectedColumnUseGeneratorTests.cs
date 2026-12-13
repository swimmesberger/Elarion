using AwesomeAssertions;
using Elarion.Generators;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Xunit;

namespace Elarion.Tests.Generators;

/// <summary>
/// Spec 0056, FR-014: every type of a module that injects <c>IColumnProtector</c> is recorded as a use of
/// <c>ElarionCapability.ProtectedColumns</c> in the module's default registration, so the composition can refuse a
/// host without a protector, naming the type.
/// </summary>
public sealed class ProtectedColumnUseGeneratorTests {
    private const string Source =
        """
        using Elarion.Abstractions.Modules;
        using Elarion.Abstractions.Protection;

        namespace Sample.Gateway {
            [AppModule("Gateway")]
            public static class GatewayModule { }

            public sealed class UpstreamSecrets(IColumnProtector protector) {
                public IColumnProtector Protector { get; } = protector;
            }

            public sealed class RotateKey {
                public RotateKey(string name, IColumnProtector protector) { }
            }

            public sealed class Unrelated(string name) {
                public string Name { get; } = name;
            }
        }

        namespace Sample.Outside {
            public sealed class NotInAModule(Elarion.Abstractions.Protection.IColumnProtector protector) {
                public object Protector { get; } = protector;
            }
        }
        """;

    [Fact]
    public void RecordsEachInjectingTypeOfAModule_AndNothingElse() {
        var (result, errors) = Run(Source);

        errors.Should().BeEmpty();
        var filler = Generated(result, "Sample_Gateway_GatewayModuleElarionModuleServices.ProtectedColumns.g.cs");
        filler.Should().Contain("static partial void AddProtectedColumns(");
        filler.Should().Contain(
            "Capability = global::Elarion.Abstractions.Hosting.ElarionCapability.ProtectedColumns, Module = \"Gateway\", "
            + "Handler = \"RotateKey\" }");
        filler.Should().Contain("Handler = \"UpstreamSecrets\" }");
        filler.Should().NotContain("Unrelated").And.NotContain("NotInAModule");
        filler.IndexOf("RotateKey", StringComparison.Ordinal).Should()
            .BeLessThan(filler.IndexOf("UpstreamSecrets", StringComparison.Ordinal), "the uses are sorted");
    }

    [Fact]
    public void AModuleWithoutAnInjectingType_GetsNoFiller() {
        var (result, _) = Run(
            """
            namespace Sample.Plain {
                [Elarion.Abstractions.Modules.AppModule("Plain")]
                public static class PlainModule { }

                public sealed class Service(string name) {
                    public string Name { get; } = name;
                }
            }
            """);

        result.GeneratedTrees.Should().NotContain(tree => tree.FilePath.EndsWith(".ProtectedColumns.g.cs", StringComparison.Ordinal));
    }

    [Fact]
    public void IrrelevantEditReusesPipeline() {
        GeneratorCacheAssert.ReusesOutputsAfterIrrelevantEdit(
            new ProtectedColumnUseGenerator(), Source, "ProtectedColumnUses", "ProtectedColumnModules");
    }

    [Fact]
    public void UnrelatedFileEditDoesNotRerunDiscovery() {
        GeneratorCacheAssert.ReusesDiscoveryAfterUnrelatedFileEdit(
            new ProtectedColumnUseGenerator(), Source, "ProtectedColumnUses");
    }

    private static (GeneratorDriverRunResult Result, IReadOnlyList<Diagnostic> Errors) Run(string source) {
        var ct = TestContext.Current.CancellationToken;
        var parseOptions = new CSharpParseOptions(LanguageVersion.Preview);
        Compilation compilation = CSharpCompilation.Create(
            "ProtectedColumnUseGeneratorTests",
            [CSharpSyntaxTree.ParseText(source, parseOptions, cancellationToken: ct)],
            ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
                .Split(Path.PathSeparator)
                .Select(path => SharedMetadataReferences.FromFile(path))
                .ToArray(),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        GeneratorDriver driver = CSharpGeneratorDriver.Create(
            [new ModuleDefaultServicesGenerator().AsSourceGenerator(), new ProtectedColumnUseGenerator().AsSourceGenerator()],
            parseOptions: parseOptions);
        driver = driver.RunGeneratorsAndUpdateCompilation(compilation, out var output, out _, ct);
        var errors = output.GetDiagnostics(ct).Where(d => d.Severity == DiagnosticSeverity.Error).ToList();
        return (driver.GetRunResult(), errors);
    }

    private static string Generated(GeneratorDriverRunResult result, string fileName) {
        return result.GeneratedTrees
            .Single(tree => string.Equals(Path.GetFileName(tree.FilePath), fileName, StringComparison.Ordinal))
            .GetText()
            .ToString();
    }
}
