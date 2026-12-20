using AwesomeAssertions;
using Elarion.Generators;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Xunit;

namespace Elarion.Tests.Generators;

public sealed class AppModuleDiscoveryGeneratorTests {
    [Fact]
    public void GenerateBootstrapper_GatesOnlySwitchableModules_AndOrdersByDerivedDependencies() {
        const string source =
            """
            [assembly: Elarion.Abstractions.Modules.SwitchableModules("AiAgent")]

            namespace Elarion.Abstractions.Modules {
                [System.AttributeUsage(System.AttributeTargets.Class)]
                public sealed class AppModuleAttribute(string name) : System.Attribute {
                    public string Name { get; } = name;
                }
            }

            namespace Elarion {
                public static class HandlerSenderServiceCollectionExtensions {
                    public static Microsoft.Extensions.DependencyInjection.IServiceCollection AddElarionHandlerSender(
                        Microsoft.Extensions.DependencyInjection.IServiceCollection services) => services;
                }

                public static class ErrorContractMonitorServiceCollectionExtensions {
                    public static Microsoft.Extensions.DependencyInjection.IServiceCollection AddElarionErrorContractMonitor(
                        Microsoft.Extensions.DependencyInjection.IServiceCollection services) => services;
                }
            }

            namespace Elarion.Pipeline {
                public static class AfterCommitServiceCollectionExtensions {
                    public static Microsoft.Extensions.DependencyInjection.IServiceCollection AddElarionAfterCommit(
                        Microsoft.Extensions.DependencyInjection.IServiceCollection services) => services;
                }
            }

            namespace Elarion.Abstractions.Serialization {
                public sealed class ElarionJsonOptions {
                    public System.Collections.Generic.IList<System.Text.Json.Serialization.Metadata.IJsonTypeInfoResolver> TypeInfoResolvers { get; } =
                        new System.Collections.Generic.List<System.Text.Json.Serialization.Metadata.IJsonTypeInfoResolver>();
                }

                public static class ElarionJsonServiceCollectionExtensions {
                    public static Microsoft.Extensions.DependencyInjection.IServiceCollection AddElarionJson(
                        Microsoft.Extensions.DependencyInjection.IServiceCollection services) => services;

                    public static Microsoft.Extensions.DependencyInjection.IServiceCollection ConfigureElarionJson(
                        Microsoft.Extensions.DependencyInjection.IServiceCollection services,
                        System.Action<ElarionJsonOptions> configure) => services;
                }
            }

            namespace Sample.Modules.Core {
                [Elarion.Abstractions.Modules.AppModule("Core")]
                public static class CoreModule {
                    public static void ConfigureServices(object services, object configuration) {
                    }
                }

                public interface IClock;
            }

            namespace Sample.Modules.AiAgent {
                [Elarion.Abstractions.Modules.AppModule("AiAgent")]
                public static class AiAgentModule {
                    public static void ConfigureServices(object services, object configuration) {
                    }

                    public static void MapEndpoints(Microsoft.AspNetCore.Routing.IEndpointRouteBuilder endpoints) {
                    }
                }

                // Injecting Core's type makes AiAgent depend on Core, so Core initializes first although "AiAgent"
                // sorts before it.
                public sealed class Agent(Sample.Modules.Core.IClock clock) {
                    public Sample.Modules.Core.IClock Clock { get; } = clock;
                }
            }
            """;

        var generated = GenerateModuleBootstrapperSource(source);

        generated.Should().Contain("global::Microsoft.AspNetCore.Routing.IEndpointRouteBuilder endpoints");
        generated.Should().Contain("public static bool IsModuleEnabled(");

        // The generated half of the composition entry (ADR-0152): the host calls it through builder.AddElarion(…),
        // so it is internal; IsModuleEnabled stays an extension method on the configuration.
        generated.Should().Contain("    internal static void Compose(global::Elarion.Abstractions.Hosting.IElarionBuilder elarion)");
        generated.Should().Contain(
            "        this global::Microsoft.AspNetCore.Routing.IEndpointRouteBuilder endpoints,");
        generated.Should().Contain(
            "        this global::Microsoft.Extensions.Configuration.IConfiguration configuration,");
        generated.Should()
            .Contain("global::Sample.Modules.Core.CoreModule.ConfigureServices(services, configuration);");
        generated.Should().Contain("if (IsModuleEnabled(configuration, \"AiAgent\"))");
        generated.Should().NotContain("if (IsModuleEnabled(configuration, \"Core\"))");
        // A module's own routes are its code (ADR-0172): they map onto a group that carries ModuleCodeMetadata.
        generated.Should().Contain(
            "global::Sample.Modules.AiAgent.AiAgentModule.MapEndpoints(global::Microsoft.AspNetCore.Builder.RoutingEndpointConventionBuilderExtensions.WithMetadata(global::Microsoft.AspNetCore.Builder.EndpointRouteBuilderExtensions.MapGroup(__elarionEndpoints, string.Empty), new global::Elarion.AspNetCore.ModuleCodeMetadata(typeof(global::Sample.Modules.AiAgent.AiAgentModule))));");
        generated.Should().Contain("\"Core\" => true,");
        generated.Should().Contain(
            "\"AiAgent\" => global::Elarion.Modules.ModuleSwitches.IsEnabled(configuration, \"AiAgent\"),");
        generated.Should().Contain("_ => false,");
        generated.Should().Contain("return new string[] { \"Core\", \"AiAgent\" };");

        // The start check runs first, against the composition: which module is switchable and what each depends on.
        generated.Should().Contain(
            "global::Elarion.Modules.ModuleSwitches.EnsureStartable(configuration, __elarionModuleSwitches);");
        generated.Should().Contain("new global::Elarion.Modules.ModuleSwitch { Name = \"Core\" },");
        generated.Should().Contain(
            "new global::Elarion.Modules.ModuleSwitch { Name = \"AiAgent\", IsSwitchable = true, DependsOn = new string[] { \"Core\" } },");

        generated.IndexOf(
                "global::Sample.Modules.Core.CoreModule.ConfigureServices",
                StringComparison.Ordinal)
            .Should()
            .BeLessThan(generated.IndexOf(
                "global::Sample.Modules.AiAgent.AiAgentModule.ConfigureServices",
                StringComparison.Ordinal));

        // Generated defaults are wired unconditionally for always-on modules and gated for switchable ones,
        // and always before the module's optional hand-written ConfigureServices.
        generated.Should().Contain(
            "global::Sample.Modules.Core.CoreModuleElarionModuleServices.ConfigureDefaultServices(services);");
        generated.Should().Contain(
            "global::Sample.Modules.AiAgent.AiAgentModuleElarionModuleServices.ConfigureDefaultServices(services);");
        generated.IndexOf(
                "global::Sample.Modules.Core.CoreModuleElarionModuleServices.ConfigureDefaultServices",
                StringComparison.Ordinal)
            .Should()
            .BeLessThan(generated.IndexOf(
                "global::Sample.Modules.Core.CoreModule.ConfigureServices",
                StringComparison.Ordinal));

        // The JSON contexts ride the modules' own registrations (ADR-0149): the bootstrapper registers the accessor
        // only, and calls no hook on a module class.
        generated.Should().Contain(
            "global::Microsoft.Extensions.DependencyInjection.ElarionJsonServiceCollectionExtensions.AddElarionJson(services);");
        generated.Should().NotContain("GetAllJsonTypeInfoResolvers").And.NotContain("GetJsonTypeInfoResolver");
    }

    private const string HostSource =
        """
        namespace Sample.Modules.Core {
            [Elarion.Abstractions.Modules.AppModule("Core")]
            public static partial class CoreModule;
        }
        """;

    // Generation follows the reference (ADR-0152): an application assembly gets the bootstrapper and the composition
    // entry; a library, a test project, ElarionBootstrapper=false and ElarionGeneration=false do not.
    [Theory]
    [InlineData(OutputKind.ConsoleApplication, null, null, null, true)]
    [InlineData(OutputKind.WindowsApplication, null, null, null, true)]
    [InlineData(OutputKind.DynamicallyLinkedLibrary, null, null, null, false)]
    [InlineData(OutputKind.ConsoleApplication, "true", null, null, false)]
    [InlineData(OutputKind.ConsoleApplication, null, "false", null, false)]
    [InlineData(OutputKind.DynamicallyLinkedLibrary, null, "true", null, true)]
    [InlineData(OutputKind.ConsoleApplication, "true", "true", null, true)]
    [InlineData(OutputKind.ConsoleApplication, null, "true", "false", false)]
    public void TheBootstrapper_IsEmittedInAnApplicationAssembly(
        OutputKind outputKind, string? isTestProject, string? bootstrapper, string? generation, bool expected) {
        var properties = new Dictionary<string, string>();
        if (isTestProject is not null) properties["IsTestProject"] = isTestProject;
        if (bootstrapper is not null) properties["ElarionBootstrapper"] = bootstrapper;
        if (generation is not null) properties["ElarionGeneration"] = generation;

        var files = GeneratedFiles(HostSource, outputKind, new RootNamespaceOptions("Sample", properties: properties));

        files.Contains("ElarionBootstrapper.g.cs").Should().Be(expected);
        files.Contains("ElarionEntry.g.cs").Should().Be(expected);
    }

    [Fact]
    public void TheEntry_ComposesThroughTheBootstrapper_OnTheHostApplicationBuilder() {
        var entry = GeneratedSource(HostSource, "ElarionEntry.g.cs");

        entry.Should().Contain("namespace Microsoft.Extensions.Hosting;");
        entry.Should().Contain("public static TBuilder AddElarion<TBuilder>(");
        entry.Should().Contain("global::System.Action<global::Elarion.Abstractions.Hosting.IElarionBuilder>? configure = null)");
        entry.Should().Contain("where TBuilder : global::Microsoft.Extensions.Hosting.IHostApplicationBuilder");
        entry.Should().Contain("global::Elarion.Hosting.ElarionComposition.Compose(builder, configure, global::Sample.ElarionBootstrapper.Compose,");
    }

    [Fact]
    public void TheComposition_CallsTheAssemblysServices_TheDispatcherOnce_AndThePackageDefaultsLast() {
        var bootstrapper = GeneratedSource(HostSource, "ElarionBootstrapper.g.cs");

        var services = bootstrapper.IndexOf("global::Sample.ElarionAssemblyServices.Register(services);", StringComparison.Ordinal);
        var dispatcher = bootstrapper.IndexOf("AddSingleton<global::Elarion.Abstractions.Dispatch.OperationDispatcher>(services, _ =>", StringComparison.Ordinal);
        var defaults = bootstrapper.IndexOf("global::Elarion.Validation.ValidationPackageDefaults.Register(elarion);", StringComparison.Ordinal);
        services.Should().BePositive();
        dispatcher.Should().BeGreaterThan(services);
        defaults.Should().BeGreaterThan(dispatcher, "a package default reads what the modules use, so it runs after them");
    }

    private static string GeneratedSource(string source, string fileName) {
        var result = Run(source, OutputKind.DynamicallyLinkedLibrary, new RootNamespaceOptions("Sample", bootstrapperHost: true));
        return result.GeneratedTrees
            .Single(tree => string.Equals(Path.GetFileName(tree.FilePath), fileName, StringComparison.Ordinal))
            .GetText()
            .ToString();
    }

    private static HashSet<string> GeneratedFiles(string source, OutputKind outputKind, RootNamespaceOptions options) {
        return Run(source, outputKind, options).GeneratedTrees
            .Select(static tree => Path.GetFileName(tree.FilePath))
            .ToHashSet(StringComparer.Ordinal);
    }

    private static GeneratorDriverRunResult Run(string source, OutputKind outputKind, RootNamespaceOptions options) {
        var parseOptions = new CSharpParseOptions(LanguageVersion.Preview);
        var compilation = CSharpCompilation.Create(
            "Sample",
            [CSharpSyntaxTree.ParseText(source, parseOptions)],
            CreateMetadataReferences(),
            new CSharpCompilationOptions(outputKind));
        GeneratorDriver driver = CSharpGeneratorDriver.Create(
            [new AppModuleDiscoveryGenerator().AsSourceGenerator(), new ModuleDefaultServicesGenerator().AsSourceGenerator(), new ModuleServiceRegistrationGenerator().AsSourceGenerator()],
            parseOptions: parseOptions,
            optionsProvider: options);
        return driver.RunGenerators(compilation, TestContext.Current.CancellationToken).GetRunResult();
    }

    private static string GenerateModuleBootstrapperSource(string source) {
        var parseOptions = new CSharpParseOptions(LanguageVersion.Preview);
        var syntaxTree = CSharpSyntaxTree.ParseText(source, parseOptions);
        var compilation = CSharpCompilation.Create(
            "AppModuleDiscoveryGeneratorTests",
            [syntaxTree],
            CreateMetadataReferences(),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        compilation.GetDiagnostics()
            .Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)
            .Should().BeEmpty();

        // The skeleton generator ships in the same assembly and emits each module's ConfigureDefaultServices
        // sibling that the bootstrapper invokes, so it runs alongside the host generator here.
        GeneratorDriver driver = CSharpGeneratorDriver
            .Create([new AppModuleDiscoveryGenerator().AsSourceGenerator(), new ModuleDefaultServicesGenerator().AsSourceGenerator(), new ModuleServiceRegistrationGenerator().AsSourceGenerator()],
                parseOptions: parseOptions, optionsProvider: RootNamespaceOptions.Host);
        driver = driver.RunGeneratorsAndUpdateCompilation(
            compilation,
            out var outputCompilation,
            out var emitDiagnostics);
        var result = driver.GetRunResult();

        emitDiagnostics
            .Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)
            .Should().BeEmpty();

        outputCompilation.GetDiagnostics()
            .Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)
            .Should().BeEmpty();

        result.Diagnostics
            .Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)
            .Should().BeEmpty();

        var generatedTree = result.GeneratedTrees.Single(tree => tree.FilePath.EndsWith(
            "ElarionBootstrapper.g.cs",
            StringComparison.Ordinal));

        return generatedTree.GetText().ToString();
    }

    private static IReadOnlyList<MetadataReference> CreateMetadataReferences() {
        var trustedPlatformAssemblies = (string?)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES");

        trustedPlatformAssemblies.Should().NotBeNull();

        // The hosts these tests compose see only the modules they declare (ADR-0207).
        return SharedMetadataReferences.WithoutPackagedModules(trustedPlatformAssemblies!.Split(Path.PathSeparator))
            .Select(path => SharedMetadataReferences.FromFile(path))
            .ToArray();
    }
}
