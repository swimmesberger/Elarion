using System.Collections.Immutable;
using AwesomeAssertions;
using Elarion.Generators;
using Elarion.Tests.Generators;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Xunit;

namespace Elarion.Tests.Analyzers;

/// <summary>
/// Shared JSON contexts and the build's checks (ADR-0180): <c>ELRPC016</c> counts a type a shared context covers as
/// covered, as the generator leaves it out, and <c>ELRPC030</c> refuses an <c>[assembly: SharedJsonContext]</c> no
/// module can contribute.
/// </summary>
public sealed class SharedJsonContextAnalyzerTests {
    private const string Usings =
        """
        using System.Threading;
        using System.Threading.Tasks;
        using Elarion.Abstractions;
        using Elarion.Abstractions.Modules;
        using Shared.Text;

        """;

    // Stamp has a private setter [JsonInclude] reaches, which a module of another assembly cannot describe.
    private const string StampModule =
        """
        namespace Sample.Docs {
            [AppModule("Docs")]
            public static class DocsModule;

            public sealed record Signed(FormattedText Text, Stamp Stamp);

            [Operation("docs.sign")]
            public sealed class Sign : IHandler<Signed, Result<Signed>> {
                public ValueTask<Result<Signed>> HandleAsync(Signed request, CancellationToken ct) => default;
            }
        }
        """;

    [Fact]
    public async Task ATypeOnlyTheSharedMetadataCanDescribe_IsCovered() {
        var shared = MetadataReference.CreateFromImage(
            SharedJsonMetadataGeneratorTests.Image(SharedJsonMetadataGeneratorTests.SharedSource, "Shared.Text"));

        var diagnostics = await AnalyzeAsync(Usings + StampModule, shared);

        diagnostics.Where(d => d.Id == "ELRPC016").Should().BeEmpty();
    }

    [Fact]
    public async Task WithoutSharedMetadata_TheSameTypeIsReported() {
        var unshared = MetadataReference.CreateFromImage(SharedJsonMetadataGeneratorTests.Image(
            SharedJsonMetadataGeneratorTests.SharedSource.Replace(
                "[assembly: Elarion.Abstractions.Serialization.SharedJsonMetadata]", ""),
            "Shared.Text"));

        var diagnostics = await AnalyzeAsync(Usings + StampModule, unshared);

        diagnostics.Where(d => d.Id == "ELRPC016").Should().HaveCount(2)
            .And.OnlyContain(d => d.GetMessage().Contains("[JsonInclude] and is declared in another assembly"));
    }

    [Fact]
    public async Task ATypeTheSharedMetadataDoesNotDescribe_IsStillTheModules() {
        // Loose has [JsonExtensionData]: the shared metadata leaves it out, so the module must list it.
        var source =
            """
            using System.Threading;
            using System.Threading.Tasks;
            using Elarion.Abstractions;
            using Elarion.Abstractions.Modules;

            [assembly: Elarion.Abstractions.Serialization.SharedJsonMetadata]

            namespace Shared.Text {
                public sealed record FormattedText(string Plain);

                public sealed class Loose {
                    [System.Text.Json.Serialization.JsonExtensionData]
                    public System.Collections.Generic.Dictionary<string, System.Text.Json.JsonElement>? Extra { get; set; }
                }
            }

            namespace Sample.Notes {
                using Shared.Text;

                [AppModule("Notes")]
                public static class NotesModule;

                public sealed record Note(FormattedText Body, Loose Extra);

                public sealed record Title(FormattedText Text);

                [Operation("notes.write")]
                public sealed class WriteNote : IHandler<Note, Result<Title>> {
                    public ValueTask<Result<Title>> HandleAsync(Note request, CancellationToken ct) => default;
                }
            }
            """;

        var diagnostics = await AnalyzeAsync(source);

        diagnostics.Where(d => d.Id == "ELRPC016").Should().ContainSingle()
            .Which.GetMessage().Should().Contain("request type 'Note'").And.Contain("[JsonExtensionData]");
    }

    [Theory]
    [InlineData("typeof(Lib.InternalJsonContext)", true)]
    [InlineData("typeof(string)", true)]
    [InlineData("typeof(Lib.NoDefaultJsonContext)", true)]
    [InlineData("typeof(Lib.PublicJsonContext)", false)]
    public async Task ASharedContextNoModuleCanContribute_IsAnError(string context, bool reported) {
        var source =
            $$"""
              [assembly: Elarion.Abstractions.Serialization.SharedJsonContext({{context}})]

              namespace Lib {
                  public sealed record Marked(string Text);

                  [System.Text.Json.Serialization.JsonSerializable(typeof(Marked))]
                  public sealed class PublicJsonContext : System.Text.Json.Serialization.JsonSerializerContext {
                      public PublicJsonContext() : base(null) { }
                      public static PublicJsonContext Default { get; } = new();
                      protected override System.Text.Json.JsonSerializerOptions? GeneratedSerializerOptions => null;
                      public override System.Text.Json.Serialization.Metadata.JsonTypeInfo? GetTypeInfo(System.Type type) => null;
                  }

                  internal sealed class InternalJsonContext : System.Text.Json.Serialization.JsonSerializerContext {
                      public InternalJsonContext() : base(null) { }
                      public static InternalJsonContext Default { get; } = new();
                      protected override System.Text.Json.JsonSerializerOptions? GeneratedSerializerOptions => null;
                      public override System.Text.Json.Serialization.Metadata.JsonTypeInfo? GetTypeInfo(System.Type type) => null;
                  }

                  public sealed class NoDefaultJsonContext : System.Text.Json.Serialization.JsonSerializerContext {
                      public NoDefaultJsonContext() : base(null) { }
                      protected override System.Text.Json.JsonSerializerOptions? GeneratedSerializerOptions => null;
                      public override System.Text.Json.Serialization.Metadata.JsonTypeInfo? GetTypeInfo(System.Type type) => null;
                  }
              }
              """;

        var diagnostics = (await AnalyzeAsync(source)).Where(d => d.Id == "ELRPC030").ToList();

        if (reported)
            diagnostics.Should().ContainSingle().Which.Severity.Should().Be(DiagnosticSeverity.Error);
        else
            diagnostics.Should().BeEmpty();
    }

    private static async Task<ImmutableArray<Diagnostic>> AnalyzeAsync(
        string source, params MetadataReference[] references) {
        var compilation = CSharpCompilation.Create(
            "SharedJsonContextAnalyzerTests",
            [CSharpSyntaxTree.ParseText(source, new CSharpParseOptions(LanguageVersion.Preview))],
            SharedJsonMetadataGeneratorTests.References().Concat(references),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        compilation.GetDiagnostics(TestContext.Current.CancellationToken)
            .Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)
            .Should().BeEmpty();

        return await compilation
            .WithAnalyzers(ImmutableArray.Create<DiagnosticAnalyzer>(
                new JsonContextCoverageAnalyzer(), new SharedJsonContextAnalyzer()))
            .GetAnalyzerDiagnosticsAsync(TestContext.Current.CancellationToken);
    }
}
