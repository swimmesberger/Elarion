using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using AwesomeAssertions;
using Elarion.Generators;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Xunit;

namespace Elarion.Tests.Serialization;

/// <summary>
/// The premise of shared JSON metadata (ADR-0180): metadata written with <c>JsonMetadataServices</c> resolves the type
/// of a property, a collection element, a nullable's underlying value, a dictionary key, a polymorphic derived type and
/// a constructor parameter through the <see cref="JsonSerializerOptions"/> resolver chain, not through the resolver
/// that declared it. So a module's generated metadata may leave out a type another resolver of the chain describes.
/// The module's metadata here is the generator's, with the shared types filtered out by <see cref="Without"/>; the
/// shared types come from System.Text.Json's own context.
/// </summary>
public sealed class SharedJsonMetadataPremiseTests {
    private static readonly Lazy<IJsonTypeInfoResolver> Module = new(CompileModuleMetadata);

    // Every type the module reaches through the shared types; the module's metadata answers for none of them.
    private static readonly HashSet<Type> SharedTypes = [
        typeof(PremiseText), typeof(PremiseRun), typeof(IReadOnlyList<PremiseRun>), typeof(PremiseKind),
        typeof(PremiseBlock), typeof(PremiseParagraph), typeof(PremiseHeading),
    ];

    private static readonly JsonSerializerOptions Canonical = new(JsonSerializerDefaults.Web) {
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true,
    };

    private static PremiseDocument Document() {
        var text = new PremiseText("Hello", [new PremiseRun("He", true), new PremiseRun("llo", false)]);
        return new PremiseDocument(
            text,
            [text, new PremiseText("World", [])],
            null,
            PremiseKind.Sent,
            new PremiseHeading(2, text),
            [new PremiseParagraph(text), new PremiseHeading(1, new PremiseText("H", []))],
            new Dictionary<PremiseKind, int> { [PremiseKind.Draft] = 1 }) { Footer = text };
    }

    [Fact]
    public void TheModulesMetadata_LeavesTheSharedTypesOut() {
        var options = new JsonSerializerOptions(Canonical) { TypeInfoResolver = new Without(Module.Value, SharedTypes) };

        foreach (var type in SharedTypes)
            options.TryGetTypeInfo(type, out _).Should().BeFalse(type.Name);

        var write = () => JsonSerializer.Serialize(Document(), options);
        write.Should().Throw<NotSupportedException>("the shared types are resolved through the chain, which lacks them");
    }

    [Fact]
    public void TheChain_ResolvesEveryShapeOfASharedType_ForWritingAndReading() {
        var expected = new JsonSerializerOptions(Canonical) { TypeInfoResolver = PremiseJsonContext.Default };
        var chained = new JsonSerializerOptions(Canonical) {
            TypeInfoResolver = JsonTypeInfoResolver.Combine(
                new Without(Module.Value, SharedTypes), PremiseSharedJsonContext.Default),
        };

        var json = JsonSerializer.Serialize(Document(), expected);
        JsonSerializer.Serialize(Document(), chained).Should().Be(json);

        var read = JsonSerializer.Deserialize<PremiseDocument>(json, chained);
        read!.Lead.Should().BeOfType<PremiseHeading>();
        JsonSerializer.Serialize(read, expected).Should().Be(json);

        // The shared type's metadata is the shared resolver's, reached through the chain.
        chained.GetTypeInfo(typeof(PremiseText)).OriginatingResolver.Should().BeSameAs(PremiseSharedJsonContext.Default);
        chained.GetTypeInfo(typeof(PremiseDocument)).OriginatingResolver.Should().NotBeSameAs(PremiseSharedJsonContext.Default);
    }

    /// <summary>A resolver that answers for every type its inner resolver does, except <c>types</c>.</summary>
    private sealed class Without(IJsonTypeInfoResolver inner, HashSet<Type> types) : IJsonTypeInfoResolver {
        public JsonTypeInfo? GetTypeInfo(Type type, JsonSerializerOptions options) =>
            types.Contains(type) ? null : inner.GetTypeInfo(type, options);
    }

    private static IJsonTypeInfoResolver CompileModuleMetadata() {
        const string source =
            """
            using System.Threading;
            using System.Threading.Tasks;
            using Elarion.Abstractions;
            using Elarion.Tests.Serialization;

            namespace Sample.Premise {
                [Elarion.Abstractions.Modules.AppModule("Premise")]
                public static class PremiseModule;

                [Operation("premise.write")]
                public sealed class Write : IHandler<PremiseDocument, Result<PremiseDocument>> {
                    public ValueTask<Result<PremiseDocument>> HandleAsync(PremiseDocument r, CancellationToken ct) => default;
                }
            }
            """;

        var parseOptions = new CSharpParseOptions(LanguageVersion.Preview);
        var compilation = CSharpCompilation.Create(
            "SharedJsonMetadataPremiseTests.Dynamic",
            [CSharpSyntaxTree.ParseText(source, parseOptions)],
            ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
            .Split(Path.PathSeparator)
            .Select(path => SharedMetadataReferences.FromFile(path)),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        CSharpGeneratorDriver.Create(new ModuleDefaultServicesGenerator())
            .WithUpdatedParseOptions(parseOptions)
            .RunGeneratorsAndUpdateCompilation(compilation, out var output, out _);

        using var image = new MemoryStream();
        var emitted = output.Emit(image);
        emitted.Success.Should().BeTrue(
            string.Join("\n", emitted.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error)));

        var metadata = Assembly.Load(image.ToArray()).GetType("Sample.Premise.PremiseModuleElarionJsonMetadata");
        metadata.Should().NotBeNull();
        return (IJsonTypeInfoResolver)metadata!.GetProperty("Default", BindingFlags.Public | BindingFlags.Static)!
            .GetValue(null)!;
    }
}

#pragma warning disable CS1591 // The premise types are test data.

public enum PremiseKind { Draft, Sent }

public sealed record PremiseRun(string Text, bool Bold);

public sealed record PremiseText(string Value, IReadOnlyList<PremiseRun> Runs);

[JsonPolymorphic(TypeDiscriminatorPropertyName = "$block")]
[JsonDerivedType(typeof(PremiseParagraph), "paragraph")]
[JsonDerivedType(typeof(PremiseHeading), "heading")]
public abstract record PremiseBlock;

public sealed record PremiseParagraph(PremiseText Text) : PremiseBlock;

public sealed record PremiseHeading(int Level, PremiseText Text) : PremiseBlock;

/// <summary>A module's contract that reaches the shared types in every shape: as a constructor parameter, in a list, as
/// a nullable reference, as a nullable enum, as a dictionary key, as a polymorphic base, and as a settable property.</summary>
public sealed record PremiseDocument(
    PremiseText Title,
    List<PremiseText> Lines,
    PremiseText? Subtitle,
    PremiseKind? Kind,
    PremiseBlock Lead,
    IReadOnlyList<PremiseBlock> Blocks,
    Dictionary<PremiseKind, int> Counts) {
    public PremiseText? Footer { get; set; }
}

/// <summary>System.Text.Json's metadata for the whole document: the reference.</summary>
[JsonSerializable(typeof(PremiseDocument))]
public sealed partial class PremiseJsonContext : JsonSerializerContext;

/// <summary>System.Text.Json's metadata for the shared types only.</summary>
[JsonSerializable(typeof(PremiseText))]
[JsonSerializable(typeof(PremiseKind))]
[JsonSerializable(typeof(PremiseBlock))]
public sealed partial class PremiseSharedJsonContext : JsonSerializerContext;
