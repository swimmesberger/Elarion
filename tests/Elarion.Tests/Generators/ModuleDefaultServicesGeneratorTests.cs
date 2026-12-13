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
            "global::Microsoft.Extensions.DependencyInjection.ElarionJsonServiceCollectionExtensions.ConfigureElarionJson(services, static o =>");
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

    // A module whose contract types Elarion's generator describes: a request with a required member, a positional
    // response reaching an enum, a list and a nullable value, an integration event, and an actor's state. Status has a
    // shape the generator does not describe, so neither it nor its handler's request is written.
    private const string Contracts =
        """
        namespace Sample.Modules {
            [Elarion.Abstractions.Modules.AppModule("Billing")]
            public static class BillingModule { }

            public enum Tier { Free, Paid }

            public sealed record GetInvoice : Elarion.Abstractions.IQuery {
                public required System.Guid Id { get; init; }
            }

            public sealed record Invoice(System.Guid Id, Tier Tier, System.Collections.Generic.IReadOnlyList<Line> Lines);

            public sealed record Line(string Sku, decimal? Amount);

            public sealed record InvoiceSent(System.Guid Id) : Elarion.Abstractions.Messaging.IIntegrationEvent;

            public sealed record Standing(int Overdue) {
                [System.Text.Json.Serialization.JsonInclude] public int Escalations { get; private set; }
            }

            public readonly record struct Status(int Code);

            public sealed record GetStatus(string Key) : Elarion.Abstractions.IQuery;

            [Elarion.Abstractions.Handler("invoices.get")]
            public sealed class GetInvoiceHandler
                : Elarion.Abstractions.IHandler<GetInvoice, Elarion.Abstractions.Result<Invoice>> {
                public System.Threading.Tasks.ValueTask<Elarion.Abstractions.Result<Invoice>> HandleAsync(
                    GetInvoice request, System.Threading.CancellationToken ct) => default;
            }

            [Elarion.Abstractions.Handler("invoices.status")]
            public sealed class GetStatusHandler
                : Elarion.Abstractions.IHandler<GetStatus, Elarion.Abstractions.Result<Status>> {
                public System.Threading.Tasks.ValueTask<Elarion.Abstractions.Result<Status>> HandleAsync(
                    GetStatus request, System.Threading.CancellationToken ct) => default;
            }

            public sealed class StandingActor(Elarion.Actors.IActorState<Standing> state);
        }
        """;

    [Fact]
    public void Metadata_DescribesTheModulesContractTypes_AndTheFillerContributesItAfterTheContexts() {
        var source = Contracts + "\nnamespace Sample.Modules { " + Context("BillingJsonContext") + " }";
        var result = Run(source);
        var texts = result.GeneratedTrees.Select(tree => tree.GetText().ToString()).ToList();

        var metadata = texts.Should().ContainSingle(text => text.Contains("class BillingModuleElarionJsonMetadata")).Subject;
        metadata.Should().Contain(
            "public sealed class BillingModuleElarionJsonMetadata : global::System.Text.Json.Serialization.JsonSerializerContext");
        foreach (var type in new[] {
                     "global::Sample.Modules.GetInvoice", "global::Sample.Modules.Invoice", "global::Sample.Modules.Line",
                     "global::Sample.Modules.Tier", "global::Sample.Modules.InvoiceSent", "global::Sample.Modules.Standing",
                     "global::System.Collections.Generic.IReadOnlyList<global::Sample.Modules.Line>", "decimal?",
                 })
            metadata.Should().Contain($"if (type == typeof({type}))");

        // A root whose closure has a shape the generator does not describe is left out whole, its request is not.
        metadata.Should().NotContain("typeof(global::Sample.Modules.Status)");
        metadata.Should().Contain("if (type == typeof(global::Sample.Modules.GetStatus))");

        // The required member is set in an object initializer, the init-only one through an UnsafeAccessor.
        metadata.Should().Contain("static args => new global::Sample.Modules.GetInvoice(){ Id = (global::System.Guid)args[0] }");
        metadata.Should().Contain("UnsafeAccessorKind.Method, Name = \"set_Id\")]");
        metadata.Should().Contain("UnsafeAccessorKind.Method, Name = \"set_Escalations\")]");
        metadata.Should().Contain("HasJsonInclude = true,");

        var filler = texts.Single(text => text.Contains("ConfigureElarionJson"));
        var context = filler.IndexOf("o.TypeInfoResolvers.Add(global::Sample.Modules.BillingJsonContext.Default);",
            StringComparison.Ordinal);
        var generated = filler.IndexOf(
            "o.TypeInfoResolvers.Add(global::Sample.Modules.BillingModuleElarionJsonMetadata.Default);",
            StringComparison.Ordinal);
        context.Should().BeGreaterThan(0);
        generated.Should().BeGreaterThan(context, "a hand-written context keeps the metadata its author wrote");
    }

    [Fact]
    public void Metadata_AModuleWithOnlyGeneratedMetadata_StillGetsAFiller() {
        var filler = GenerateFiller(Contracts);

        filler.Should().Contain("o.TypeInfoResolvers.Add(global::Sample.Modules.BillingModuleElarionJsonMetadata.Default);");
        filler.Should().NotContain("JsonContext.Default");
    }

    [Fact]
    public void Metadata_DescribesTheValueTypesOfTheModulesSettings() {
        // A module whose only serialized types are its settings' values: the settings manager writes each value as
        // JSON, so they are roots of the module's metadata like its handlers' requests (gap: a bool? setting failed to
        // save until the module declared a context of its own).
        const string source =
            """
            namespace Sample.Modules {
                [Elarion.Abstractions.Modules.AppModule("Gateway")]
                public static class GatewayModule { }

                public enum Mode { Off, On }

                public sealed record Window(int From, int To);

                [Elarion.Abstractions.Settings.SettingDefinitions]
                internal static class GatewaySettings {
                    public static Elarion.Abstractions.Settings.SettingDefinition<bool?> Enabled { get; } = null!;
                    public static Elarion.Abstractions.Settings.SettingDefinition<int?> TimeoutSeconds { get; } = null!;
                    public static Elarion.Abstractions.Settings.SettingDefinition<string> TimeZone { get; } = null!;
                    public static readonly Elarion.Abstractions.Settings.SettingDefinition<Mode> DefaultMode = null!;
                    public static Elarion.Abstractions.Settings.SettingDefinition<Window> Quiet { get; } = null!;
                }

                // Not a settings container: its definitions are no roots.
                internal static class Elsewhere {
                    public static Elarion.Abstractions.Settings.SettingDefinition<System.DateOnly> Ignored { get; } = null!;
                }
            }
            """;

        var metadata = Run(source).GeneratedTrees.Select(tree => tree.GetText().ToString())
            .Should().ContainSingle(text => text.Contains("class GatewayModuleElarionJsonMetadata")).Subject;

        foreach (var type in new[] {
                     "bool?", "int?", "string", "global::Sample.Modules.Mode", "global::Sample.Modules.Window",
                 })
            metadata.Should().Contain($"if (type == typeof({type}))");
        metadata.Should().NotContain("typeof(global::System.DateOnly)");
    }

    [Theory]
    [InlineData("ModuleDefaultsModules")]
    [InlineData("ModuleDefaultsJsonFillers")]
    [InlineData("ModuleDefaultsJsonMetadata")]
    public void Generator_ReusesOutputs_AfterIrrelevantEdit(string trackingName) {
        var source = Contracts + "\nnamespace Sample.Modules { " + Context("BillingJsonContext") + " }";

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
