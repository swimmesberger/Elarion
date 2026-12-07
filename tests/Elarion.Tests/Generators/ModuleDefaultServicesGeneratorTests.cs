using AwesomeAssertions;
using Elarion.Generators;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Xunit;

namespace Elarion.Tests.Generators;

public sealed class ModuleDefaultServicesGeneratorTests {
    [Fact]
    public void Skeleton_EmitsSiblingClassWithConfigureDefaultServicesAndHooks() {
        const string source =
            """
            namespace Sample.Modules {
                [Elarion.Abstractions.Modules.AppModule("Billing")]
                public static class BillingModule { }
            }
            """;

        var generated = GenerateSibling(source);

        generated.Should().Contain("public static partial class BillingModuleElarionModuleServices");
        generated.Should().Contain(
            "public static global::Microsoft.Extensions.DependencyInjection.IServiceCollection ConfigureDefaultServices(");
        foreach (var hook in new[] {
                     "AddHandlers", "AddServices", "AddValidators", "AddScheduledJobs", "AddEventConsumers",
                     "AddModuleApi"
                 }) {
            generated.Should().Contain($"        {hook}(services);");
            generated.Should().Contain(
                $"static partial void {hook}(global::Microsoft.Extensions.DependencyInjection.IServiceCollection services);");
        }
    }

    [Fact]
    public void Skeleton_GlobalNamespaceModule_EmitsCompilableSibling() {
        const string source =
            """
            [Elarion.Abstractions.Modules.AppModule("Root")]
            public static class RootModule { }
            """;

        var generated = GenerateSibling(source);

        generated.Should().Contain("public static partial class RootModuleElarionModuleServices");
        generated.Should().NotContain("namespace ");
    }

    [Fact]
    public void Skeleton_DeclaresJsonTypeInfoResolverHook() {
        const string source =
            """
            namespace Sample.Modules {
                [Elarion.Abstractions.Modules.AppModule("Billing")]
                public static class BillingModule { }
            }
            """;

        var generated = GenerateSibling(source);

        generated.Should().Contain("        AddJsonTypeInfoResolver(services);");
        generated.Should().Contain(
            "static partial void AddJsonTypeInfoResolver(global::Microsoft.Extensions.DependencyInjection.IServiceCollection services);");

        // Appended last, so the pre-existing hooks keep their emitted call order.
        generated.IndexOf("        AddJsonTypeInfoResolver(services);", StringComparison.Ordinal)
            .Should().BeGreaterThan(generated.IndexOf("        AddClientEvents(services);", StringComparison.Ordinal));
    }

    // A complete context, as System.Text.Json's generator would finish it: the generator under test only names
    // Default, and System.Text.Json's generator does not run in these tests.
    private static string Context(string name, string accessibility = "public", string modifiers = "sealed partial") =>
        $$"""
          [System.Text.Json.Serialization.JsonSerializable(typeof(int))]
          {{accessibility}} {{modifiers}} class {{name}} : System.Text.Json.Serialization.JsonSerializerContext {
              public {{name}}() : base(null) { }
              public static {{name}} Default { get; } = new();
              protected override System.Text.Json.JsonSerializerOptions? GeneratedSerializerOptions => null;
              public override System.Text.Json.Serialization.Metadata.JsonTypeInfo? GetTypeInfo(System.Type type) => null;
          }
          """;

    [Fact]
    public void Json_ContributesTheContextsUnderTheModuleNamespace_SortedByFullName() {
        var source =
            $$"""
              namespace Sample.Modules {
                  [Elarion.Abstractions.Modules.AppModule("Billing")]
                  public static class BillingModule { }

                  {{Context("InvoicesJsonContext")}}
              }

              namespace Sample.Modules.Serialization {
                  {{Context("ClientsJsonContext", "internal")}}
              }
              """;

        var filler = GenerateFiller(source);

        filler.Should().Contain(
            "    static partial void AddJsonTypeInfoResolver(global::Microsoft.Extensions.DependencyInjection.IServiceCollection services)");
        filler.Should().Contain(
            "global::Elarion.Abstractions.Serialization.ElarionJsonServiceCollectionExtensions.ConfigureElarionJson(services, static o =>");
        var invoices = filler.IndexOf("o.TypeInfoResolvers.Add(global::Sample.Modules.InvoicesJsonContext.Default);",
            StringComparison.Ordinal);
        var clients = filler.IndexOf(
            "o.TypeInfoResolvers.Add(global::Sample.Modules.Serialization.ClientsJsonContext.Default);",
            StringComparison.Ordinal);
        invoices.Should().BeGreaterThan(0);
        clients.Should().BeGreaterThan(0);
        invoices.Should().BeLessThan(clients, "the contexts are contributed in ordinal order of their full names");
    }

    [Fact]
    public void Json_AContextBelongsToTheModuleWithTheLongestNamespace() {
        var source =
            $$"""
              namespace Sample {
                  [Elarion.Abstractions.Modules.AppModule("Outer")]
                  public static class OuterModule { }
              }

              namespace Sample.Inner {
                  [Elarion.Abstractions.Modules.AppModule("Inner")]
                  public static class InnerModule { }

                  {{Context("InnerJsonContext")}}
              }
              """;

        var fillers = Run(source).GeneratedTrees
            .Select(tree => tree.GetText().ToString())
            .Where(text => text.Contains("ConfigureElarionJson"))
            .ToList();

        fillers.Should().ContainSingle()
            .Which.Should().Contain("public static partial class InnerModuleElarionModuleServices")
            .And.Contain("global::Sample.Inner.InnerJsonContext.Default");
    }

    [Fact]
    public void Json_AModulePartContributesEveryContextOfTheAssembly() {
        var source =
            $$"""
              [assembly: Elarion.Abstractions.Modules.ModulePart("Billing")]

              namespace Anywhere.At.All {
                  {{Context("ExportJsonContext", "internal")}}
              }
              """;

        var filler = GenerateFiller(source);

        filler.Should().Contain("public static partial class BillingModulePartElarionModuleServices");
        filler.Should().Contain("o.TypeInfoResolvers.Add(global::Anywhere.At.All.ExportJsonContext.Default);");
    }

    [Theory]
    [InlineData("namespace Elsewhere { CONTEXT }")]
    [InlineData("namespace Sample.Modules { public static class Holder { private sealed partial class Hidden : System.Text.Json.Serialization.JsonSerializerContext { public Hidden() : base(null) { } public static Hidden Default { get; } = new(); protected override System.Text.Json.JsonSerializerOptions? GeneratedSerializerOptions => null; public override System.Text.Json.Serialization.Metadata.JsonTypeInfo? GetTypeInfo(System.Type type) => null; } } }")]
    [InlineData("namespace Sample.Modules { public sealed class NotPartial : System.Text.Json.Serialization.JsonSerializerContext { public NotPartial() : base(null) { } public static NotPartial Default { get; } = new(); protected override System.Text.Json.JsonSerializerOptions? GeneratedSerializerOptions => null; public override System.Text.Json.Serialization.Metadata.JsonTypeInfo? GetTypeInfo(System.Type type) => null; } }")]
    [InlineData("namespace Sample.Modules { [System.Text.Json.Serialization.JsonSerializable(typeof(int))] public abstract partial class Base : System.Text.Json.Serialization.JsonSerializerContext { protected Base() : base(null) { } } }")]
    public void Json_ContributesNoContext_TheModuleRegistrationCannotName(string declaration) {
        // Outside every module; nested private; not partial (System.Text.Json gives it no Default); abstract.
        var source =
            """
            namespace Sample.Modules {
                [Elarion.Abstractions.Modules.AppModule("Billing")]
                public static class BillingModule { }
            }

            """ + declaration.Replace("CONTEXT", Context("HostJsonContext"));

        var result = Run(source);

        // The declared-but-unimplemented hook elides to a no-op, so a module with no JSON context costs nothing.
        result.GeneratedTrees
            .Any(tree => tree.GetText().ToString().Contains("ConfigureElarionJson"))
            .Should().BeFalse();
    }

    [Fact]
    public void Json_EmitsNoFiller_WhenModuleHasNoContext() {
        const string source =
            """
            namespace Sample.Modules {
                [Elarion.Abstractions.Modules.AppModule("Billing")]
                public static class BillingModule { }
            }
            """;

        var result = Run(source);

        result.GeneratedTrees
            .Any(tree => tree.GetText().ToString().Contains("ConfigureElarionJson"))
            .Should().BeFalse();
    }

    [Theory]
    [InlineData("ModuleDefaultsModules")]
    [InlineData("ModuleDefaultsJsonFillers")]
    public void Generator_ReusesOutputs_AfterIrrelevantEdit(string trackingName) {
        var source =
            $$"""
              namespace Sample.Modules {
                  [Elarion.Abstractions.Modules.AppModule("Billing")]
                  public static class BillingModule { }

                  {{Context("BillingJsonContext")}}
              }
              """;

        GeneratorCacheAssert.ReusesOutputsAfterIrrelevantEdit(
            new ModuleDefaultServicesGenerator(), source, trackingName);
    }

    [Fact]
    public void Skeleton_NoModules_EmitsNothing() {
        const string source =
            """
            namespace Sample.Modules {
                public static class NotAModule { }
            }
            """;

        var result = Run(source);

        result.GeneratedTrees
            .Any(tree => tree.GetText().ToString().Contains("ConfigureDefaultServices"))
            .Should().BeFalse();
    }

    private static string GenerateSibling(string source) {
        var result = Run(source);
        return result.GeneratedTrees
            .Select(tree => tree.GetText().ToString())
            .Single(text => text.Contains("ConfigureDefaultServices"));
    }

    private static string GenerateFiller(string source) {
        var result = Run(source);
        return result.GeneratedTrees
            .Select(tree => tree.GetText().ToString())
            .Single(text => text.Contains("ConfigureElarionJson"));
    }

    private static GeneratorDriverRunResult Run(string source) {
        var parseOptions = new CSharpParseOptions(LanguageVersion.Preview);
        var syntaxTree = CSharpSyntaxTree.ParseText(source, parseOptions);
        var compilation = CSharpCompilation.Create(
            "ModuleDefaultServicesGeneratorTests",
            [syntaxTree],
            CreateMetadataReferences(),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        compilation.GetDiagnostics()
            .Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)
            .Should().BeEmpty();

        var driver = CSharpGeneratorDriver.Create(new ModuleDefaultServicesGenerator())
            .WithUpdatedParseOptions(parseOptions);
        driver = driver.RunGeneratorsAndUpdateCompilation(
            compilation,
            out var outputCompilation,
            out var generatorDiagnostics);

        generatorDiagnostics
            .Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)
            .Should().BeEmpty();

        outputCompilation.GetDiagnostics()
            .Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)
            .Should().BeEmpty();

        return driver.GetRunResult();
    }

    private static IReadOnlyList<MetadataReference> CreateMetadataReferences() {
        var trustedPlatformAssemblies = (string?)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES");
        trustedPlatformAssemblies.Should().NotBeNull();

        return trustedPlatformAssemblies!
            .Split(Path.PathSeparator)
            .Select(path => SharedMetadataReferences.FromFile(path))
            .ToArray();
    }
}
