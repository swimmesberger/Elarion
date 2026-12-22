using AwesomeAssertions;
using Elarion.Generators;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Xunit;

namespace Elarion.Tests.Generators;

/// <summary>
/// ADR-0184: a request member's initializer is read from source. The generated JSON metadata publishes which members
/// have one, so the schema export keeps them optional, and <c>ELRPC023</c> warns about a value-type member the schema
/// lists as required while the serializer binds its default when a caller leaves it out.
/// </summary>
public sealed class RequestMemberDefaultsGeneratorTests {
    private static string Handler(string command, string transports = "") =>
        $$"""
          #nullable enable
          using System;
          using System.ComponentModel.DataAnnotations;
          using System.Text.Json.Serialization;
          using System.Threading;
          using System.Threading.Tasks;
          using Elarion.Abstractions;

          namespace Sample.Raises;

          [Elarion.Abstractions.Modules.AppModule("Raises")]
          public static class RaisesModule;

          public enum Condition { Strong, Weak }

          {{command}}

          [Operation("raises.start"{{transports}})]
          public sealed class StartRaise : IHandler<Command, Result<string>> {
              public ValueTask<Result<string>> HandleAsync(Command request, CancellationToken ct) => default;
          }
          """;

    [Fact]
    public void AValueTypeMemberWithoutAnInitializer_IsReported() {
        var diagnostics = Diagnostics(Handler(
            """
            public sealed class Command {
                public bool StartRaising { get; set; }
                public int Page { get; init; }
                public Condition Condition { get; set; } = default;
                public Guid Owner { get; set; } = default!;
            }
            """));

        diagnostics.Should().OnlyContain(d => d.Id == "ELRPC023" && d.Severity == DiagnosticSeverity.Warning);
        diagnostics.Select(d => d.GetMessage()).Should().HaveCount(4)
            .And.Contain(m => m.Contains("'Command.StartRaising'") && m.Contains("non-nullable 'bool'"))
            .And.Contain(m => m.Contains("'Command.Page'"))
            .And.Contain(m => m.Contains("'Command.Condition'"))
            .And.Contain(m => m.Contains("'Command.Owner'"));
        diagnostics.Select(static d => d.Location.GetLineSpan().StartLinePosition.Line)
            .Should().BeEquivalentTo([16, 17, 18, 19], "each is reported at its member");
    }

    [Fact]
    public void TheCheck_KeepsTheManifestCached_AfterAnIrrelevantEdit() {
        var source = Handler(
            """
            public sealed class Command {
                public bool StartRaising { get; set; }
            }
            """);

        GeneratorCacheAssert.ReusesOutputsAfterIrrelevantEdit(
            new ElarionManifestGenerator(), source, "ManifestRpcMethods", "Manifest");
    }

    [Fact]
    public void AMemberWithADefaultOrThatTheSerializerRequires_IsNotReported() {
        var diagnostics = Diagnostics(Handler(
            """
            public sealed class Command {
                public bool StartRaising { get; set; } = false;
                public Condition Condition { get; set; } = Condition.Strong;
                public int Take { get; init; } = (50);
                public required Guid Id { get; init; }
                [JsonRequired] public int Must { get; set; }
                [Required] public int Marked { get; set; }
                public int? Optional { get; set; }
                public string Name { get; set; } = "";
                [JsonIgnore] public int Hidden { get; set; }
                public int Computed => Take * 2;
                public int ReadOnly { get; }
            }
            """));

        diagnostics.Should().BeEmpty();
    }

    [Fact]
    public void AConstructorParameter_IsRequiredByTheSerializer_AndNotReported() {
        var diagnostics = Diagnostics(Handler(
            """
            public sealed record Command(Guid Id, int Page, bool Flag = false);
            """));

        diagnostics.Should().BeEmpty();
    }

    [Fact]
    public void ANestedRequestType_IsChecked() {
        var diagnostics = Diagnostics(Handler(
            """
            public sealed record Command(Guid Id, System.Collections.Generic.IReadOnlyList<Line> Lines);

            public sealed class Line {
                public decimal Amount { get; set; }
            }
            """));

        diagnostics.Should().ContainSingle(d => d.Id == "ELRPC023")
            .Which.GetMessage().Should().Contain("'Line.Amount'").And.Contain("Sample.Raises.StartRaise");
    }

    [Fact]
    public void AHandlerOnlyOnAConnection_IsNotChecked() {
        var diagnostics = Diagnostics(Handler(
            """
            public sealed class Command {
                public bool StartRaising { get; set; }
            }
            """,
            ", Transports = OperationTransports.Connection"));

        diagnostics.Should().BeEmpty();
    }

    [Fact]
    public void TheGeneratedMetadata_ListsTheMembersDeclaredWithAnInitializer() {
        var source = Handler(
            """
            public sealed class Command {
                public bool StartRaising { get; set; } = false;
                public Condition Condition { get; set; } = Condition.Strong;
                public int Plain { get; set; }
                public int Cleared { get; set; } = default;
                public string? Note { get; set; } = null;
            }
            """);

        var metadata = SharedJsonMetadataGeneratorTests.Generated(
            SharedJsonMetadataGeneratorTests.Run(source, "Sample.Raises"), "class RaisesModuleElarionJsonMetadata");

        metadata.Should().Contain(
            "IJsonTypeInfoResolver, global::Elarion.Abstractions.Serialization.IJsonMemberInitializers");
        metadata.Should().Contain(
            """
                bool global::Elarion.Abstractions.Serialization.IJsonMemberInitializers.HasInitializer(global::System.Type type, string property)
                {
                    if (type == typeof(global::Sample.Raises.Command))
                        return property is "StartRaising" or "Condition";
                    return false;
                }
            """);
    }

    private static IReadOnlyList<Diagnostic> Diagnostics(string source) {
        var parseOptions = new CSharpParseOptions(LanguageVersion.Preview);
        var compilation = CSharpCompilation.Create(
            "RequestMemberDefaults",
            [CSharpSyntaxTree.ParseText(source, parseOptions)],
            ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
            .Split(Path.PathSeparator).Select(p => (MetadataReference)SharedMetadataReferences.FromFile(p)),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        compilation.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).Should().BeEmpty();

        GeneratorDriver driver = CSharpGeneratorDriver.Create(
            [new ElarionManifestGenerator().AsSourceGenerator()], parseOptions: parseOptions);
        return driver.RunGenerators(compilation, TestContext.Current.CancellationToken).GetRunResult().Diagnostics
            .Where(d => d.Id.StartsWith("ELRPC", StringComparison.Ordinal) && d.Id != "ELRPC016")
            .ToList();
    }
}
