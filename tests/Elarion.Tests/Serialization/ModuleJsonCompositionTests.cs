using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using AwesomeAssertions;
using Elarion.Abstractions.Serialization;
using Elarion.Generators;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Elarion.Tests.Serialization;

/// <summary>
/// Pins the self-contained module composition contract: a container that only calls a module's generated
/// <c>ConfigureDefaultServices</c> — the composition a test host or any non-host assembly can reach, since the
/// host-assembly <c>ElarionBootstrapper</c> is out of reach by construction — must still resolve
/// <see cref="IElarionJsonSerialization"/> with the JSON context under the module's namespace in the chain (ADR-0149).
/// Compiles the module with <see cref="ModuleDefaultServicesGenerator"/>, loads it, and executes the emitted code,
/// so a renamed hook or a changed filler body fails here rather than at a consumer's runtime.
/// </summary>
public sealed class ModuleJsonCompositionTests {
    [Fact]
    public void ConfigureDefaultServices_Alone_ContributesTheContextUnderTheModuleNamespace() {
        var assembly = CompileModule();
        var services = new ServiceCollection();

        InvokeConfigureDefaultServices(assembly, services);

        // No AddElarion, no AddElarionJson, no hand-written ConfigureElarionJson and no hook on the module class: the
        // module's own registration finds the context under its namespace and brings it and the accessor along.
        var serialization = services.BuildServiceProvider().GetRequiredService<IElarionJsonSerialization>();
        var info = serialization.GetTypeInfo<ModuleCompositionDto>();

        var json = JsonSerializer.Serialize(new ModuleCompositionDto { Name = "typed-setting" }, info);
        json.Should().Be("{\"name\":\"typed-setting\"}");
        JsonSerializer.Deserialize(json, info).Should().Be(new ModuleCompositionDto { Name = "typed-setting" });
    }

    [Fact]
    public void ConfigureDefaultServices_ComposedWithTheHostContribution_ContributesTheContextOnce() {
        // A host may contribute the module's context again (a test host that composes the module and adds it by hand).
        // The chain must look exactly as it does with the module's own contribution alone.
        var assembly = CompileModule();
        var services = new ServiceCollection();

        InvokeConfigureDefaultServices(assembly, services);
        InvokeConfigureDefaultServices(assembly, services);
        services.ConfigureElarionJson(o => o.TypeInfoResolvers.Add(ContextOf(assembly)));

        var options = services.BuildServiceProvider().GetRequiredService<IElarionJsonSerialization>().Options;

        // The module's own contribution alone defines the chain; the host contributing the same context again must
        // not grow it (resolvers are wrapped after composition, so compare sizes rather than identities).
        var moduleOnly = new ServiceCollection();
        InvokeConfigureDefaultServices(assembly, moduleOnly);
        var moduleOnlyOptions = moduleOnly.BuildServiceProvider().GetRequiredService<IElarionJsonSerialization>().Options;
        options.TypeInfoResolverChain.Should().HaveCount(moduleOnlyOptions.TypeInfoResolverChain.Count);
    }

    private static void InvokeConfigureDefaultServices(Assembly assembly, IServiceCollection services) {
        var sibling = assembly.GetType("Sample.Composition.CompositionModuleElarionModuleServices");
        sibling.Should().NotBeNull("the generator emits the sibling class next to the [AppModule] type");

        var configure = sibling!.GetMethod("ConfigureDefaultServices", BindingFlags.Public | BindingFlags.Static);
        configure.Should().NotBeNull();
        configure!.Invoke(null, [services]);
    }

    private static System.Text.Json.Serialization.Metadata.IJsonTypeInfoResolver ContextOf(Assembly assembly) {
        var context = assembly.GetType("Sample.Composition.Serialization.CompositionJsonContext");
        context.Should().NotBeNull();
        return (System.Text.Json.Serialization.Metadata.IJsonTypeInfoResolver)context!
            .GetProperty("Default", BindingFlags.Public | BindingFlags.Static)!.GetValue(null)!;
    }

    private static Assembly CompileModule() {
        // The module class declares nothing but the attribute; the context lies under its namespace. System.Text.Json's
        // generator does not run here, so the context finishes itself the way that generator would (a Default instance)
        // and answers with the metadata of a context of this test assembly: what is under test is that the emitted
        // ConfigureDefaultServices finds the context and routes it into ConfigureElarionJson.
        const string source =
            """
            namespace Sample.Composition {
                [Elarion.Abstractions.Modules.AppModule("Composition")]
                public static class CompositionModule;
            }

            namespace Sample.Composition.Serialization {
                [System.Text.Json.Serialization.JsonSerializable(typeof(Elarion.Tests.Serialization.ModuleCompositionDto))]
                internal sealed partial class CompositionJsonContext
                    : System.Text.Json.Serialization.JsonSerializerContext,
                      System.Text.Json.Serialization.Metadata.IJsonTypeInfoResolver {
                    public CompositionJsonContext() : base(null) { }

                    public static CompositionJsonContext Default { get; } = new();

                    protected override System.Text.Json.JsonSerializerOptions? GeneratedSerializerOptions => null;

                    public override System.Text.Json.Serialization.Metadata.JsonTypeInfo? GetTypeInfo(System.Type type) =>
                        Elarion.Tests.Serialization.ModuleCompositionJsonContext.Default.GetTypeInfo(type);

                    System.Text.Json.Serialization.Metadata.JsonTypeInfo?
                        System.Text.Json.Serialization.Metadata.IJsonTypeInfoResolver.GetTypeInfo(
                            System.Type type, System.Text.Json.JsonSerializerOptions options) =>
                        ((System.Text.Json.Serialization.Metadata.IJsonTypeInfoResolver)
                            Elarion.Tests.Serialization.ModuleCompositionJsonContext.Default).GetTypeInfo(type, options);
                }
            }
            """;

        var ct = TestContext.Current.CancellationToken;
        var parseOptions = new CSharpParseOptions(LanguageVersion.Preview);
        var compilation = CSharpCompilation.Create(
            "ModuleJsonCompositionTests.Dynamic",
            [CSharpSyntaxTree.ParseText(source, parseOptions, cancellationToken: ct)],
            CreateMetadataReferences(),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        var driver = CSharpGeneratorDriver
            .Create(new ModuleDefaultServicesGenerator())
            .WithUpdatedParseOptions(parseOptions);
        driver.RunGeneratorsAndUpdateCompilation(compilation, out var output, out _, ct);

        using var image = new MemoryStream();
        var emitResult = output.Emit(image, cancellationToken: ct);
        emitResult.Success.Should().BeTrue(
            string.Join("\n", emitResult.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error)));
        return Assembly.Load(image.ToArray());
    }

    private static IReadOnlyList<MetadataReference> CreateMetadataReferences() {
        // The test host's TPA list carries the real Elarion assemblies and this test assembly, so the generated
        // code compiles against exactly what an application compiles against.
        var trustedPlatformAssemblies = (string?)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES");
        trustedPlatformAssemblies.Should().NotBeNull();

        return trustedPlatformAssemblies!
            .Split(Path.PathSeparator)
            .Select(path => SharedMetadataReferences.FromFile(path))
            .ToArray();
    }
}

/// <summary>A module-owned payload shape; public so the dynamically compiled module can name its context.</summary>
public sealed record ModuleCompositionDto {
    /// <summary>The payload's only member.</summary>
    public string Name { get; init; } = string.Empty;
}

/// <summary>The metadata the dynamically compiled module's context answers with.</summary>
[JsonSerializable(typeof(ModuleCompositionDto))]
public sealed partial class ModuleCompositionJsonContext : JsonSerializerContext;
