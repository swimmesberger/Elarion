using System.Reflection;
using System.Runtime.Loader;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using AwesomeAssertions;
using Elarion.Abstractions.Serialization;
using Elarion.Tests.Generators;
using Microsoft.CodeAnalysis;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Elarion.Tests.Serialization;

/// <summary>
/// Shared JSON metadata end to end (ADR-0180): a shared library and two modules, each compiled on its own with Elarion's
/// generator and loaded together. A module's metadata leaves the shared types out, its registration contributes the
/// shared class, and the canonical options write and read the module's contracts through both.
/// </summary>
public sealed class SharedJsonMetadataTests {
    private const string EchoSource =
        """
        using System.Threading;
        using System.Threading.Tasks;
        using Elarion.Abstractions;
        using Shared.Text;

        namespace Sample.Echo {
            [Elarion.Abstractions.Modules.AppModule("Echo")]
            public static class EchoModule;

            [Operation("echo.block")]
            public sealed class EchoBlock : IHandler<Block, Result<Block>> {
                public ValueTask<Result<Block>> HandleAsync(Block request, CancellationToken ct) => default;
            }
        }
        """;

    // The property order of the records, the discriminator first, the enum as its number: what the canonical options
    // write, so a read and a write give the same text back.
    private const string DocumentJson =
        """{"title":{"plain":"Hi","runs":[{"text":"Hi","style":1}]},"lines":[{"plain":"a","runs":[]}],"style":0,"lead":"""
        + """{"$block":"heading","level":2,"text":{"plain":"H","runs":[]}},"stamp":{"by":"ada"},"count":3}""";

    private static readonly Lazy<Loaded> Assemblies = new(Load);

    [Fact]
    public void AModuleComposedAlone_WritesAndReadsTheSharedTypes() {
        var loaded = Assemblies.Value;
        var serialization = Compose(loaded.Docs);
        var document = loaded.Docs.GetType("Sample.Docs.Document")!;

        var read = JsonSerializer.Deserialize(DocumentJson, serialization.GetTypeInfo(document));
        JsonSerializer.Serialize(read, serialization.GetTypeInfo(document)).Should().Be(DocumentJson);

        // The private setter [JsonInclude] reaches, which only the shared library's own metadata can describe.
        var stamp = document.GetProperty("Stamp")!.GetValue(read)!;
        stamp.GetType().GetProperty("By")!.GetValue(stamp).Should().Be("ada");
    }

    [Fact]
    public void TheSharedTypes_AreTheSharedClasssMetadata_AndNotTheModules() {
        var loaded = Assemblies.Value;
        var serialization = Compose(loaded.Docs);
        var docsMetadata = Default(loaded.Docs, "Sample.Docs.DocsModuleElarionJsonMetadata");
        var sharedMetadata = Default(loaded.Shared, "Shared.Text.ElarionSharedJsonMetadata");

        var formatted = loaded.Shared.GetType("Shared.Text.FormattedText")!;
        docsMetadata.GetTypeInfo(formatted, new JsonSerializerOptions()).Should().BeNull();
        serialization.GetTypeInfo(formatted).OriginatingResolver.Should().BeSameAs(sharedMetadata);
        serialization.GetTypeInfo(loaded.Docs.GetType("Sample.Docs.Document")!).OriginatingResolver
            .Should().BeSameAs(docsMetadata);
    }

    [Fact]
    public void TwoModules_ContributeTheSharedClassOnce() {
        var loaded = Assemblies.Value;
        List<IJsonTypeInfoResolver>? resolvers = null;
        var serialization = Compose(
            [loaded.Docs, loaded.Echo],
            services => services.ConfigureElarionJson(o => resolvers = o.TypeInfoResolvers.ToList()));

        var block = loaded.Shared.GetType("Shared.Text.Block")!;
        const string heading = """{"$block":"heading","level":1,"text":{"plain":"x","runs":[]}}""";
        JsonSerializer.Serialize(JsonSerializer.Deserialize(heading, serialization.GetTypeInfo(block)),
            serialization.GetTypeInfo(block)).Should().Be(heading);

        var sharedMetadata = Default(loaded.Shared, "Shared.Text.ElarionSharedJsonMetadata");
        resolvers.Should().ContainSingle(resolver => ReferenceEquals(resolver, sharedMetadata));
    }

    private static IJsonTypeInfoResolver Default(Assembly assembly, string type) =>
        (IJsonTypeInfoResolver)assembly.GetType(type)!.GetProperty("Default", BindingFlags.Public | BindingFlags.Static)!
            .GetValue(null)!;

    private static IElarionJsonSerialization Compose(Assembly module) => Compose([module], null);

    private static IElarionJsonSerialization Compose(Assembly[] modules, Action<IServiceCollection>? after) {
        var services = new ServiceCollection();
        foreach (var module in modules)
            module.GetTypes().Single(type => type.Name.EndsWith("ModuleElarionModuleServices", StringComparison.Ordinal))
                .GetMethod("ConfigureDefaultServices", BindingFlags.Public | BindingFlags.Static)!
                .Invoke(null, [services]);
        after?.Invoke(services);
        var serialization = services.BuildServiceProvider().GetRequiredService<IElarionJsonSerialization>();
        _ = serialization.Options;
        return serialization;
    }

    private sealed record Loaded(Assembly Shared, Assembly Docs, Assembly Echo);

    private static Loaded Load() {
        var sharedImage = SharedJsonMetadataGeneratorTests.Image(SharedJsonMetadataGeneratorTests.SharedSource, "Shared.Text");
        var sharedReference = MetadataReference.CreateFromImage(sharedImage);
        var docsImage = SharedJsonMetadataGeneratorTests.Image(
            SharedJsonMetadataGeneratorTests.ModuleSource, "Sample.Docs", sharedReference);
        var echoImage = SharedJsonMetadataGeneratorTests.Image(EchoSource, "Sample.Echo", sharedReference);

        var context = new TestLoadContext();
        return new Loaded(context.Add(sharedImage), context.Add(docsImage), context.Add(echoImage));
    }

    /// <summary>Loads the compiled images side by side, so a module finds the shared library it was compiled against;
    /// everything else comes from the default context, so Elarion's types are the test's own.</summary>
    private sealed class TestLoadContext() : AssemblyLoadContext(nameof(SharedJsonMetadataTests)) {
        private readonly Dictionary<string, Assembly> _loaded = new(StringComparer.Ordinal);

        public Assembly Add(byte[] image) {
            var assembly = LoadFromStream(new MemoryStream(image));
            _loaded[assembly.GetName().Name!] = assembly;
            return assembly;
        }

        protected override Assembly? Load(AssemblyName assemblyName) =>
            _loaded.GetValueOrDefault(assemblyName.Name!);
    }
}
