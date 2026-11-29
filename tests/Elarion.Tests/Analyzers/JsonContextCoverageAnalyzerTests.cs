using System.Collections.Immutable;
using AwesomeAssertions;
using Elarion.Generators;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Xunit;

namespace Elarion.Tests.Analyzers;

/// <summary>
/// Covers ELRPC016 (<see cref="JsonContextCoverageAnalyzer"/>): a <c>[Handler]</c>'s request or response type that no
/// <c>JsonSerializerContext</c> of its assembly lists or reaches.
/// </summary>
public sealed class JsonContextCoverageAnalyzerTests {
    private const string Usings =
        """
        using System.Collections.Generic;
        using System.Text.Json.Serialization;
        using System.Threading;
        using System.Threading.Tasks;
        using Elarion.Abstractions;
        using Elarion.Abstractions.Results;

        """;

    private const string GetClient =
        """
            [Handler("clients.get")]
            public sealed class GetClient : IHandler<GetClient.Query, Result<GetClient.Response>> {
                public sealed record Query(int Id) : IQuery;
                public sealed record Response(int Id, Address Address);
                public sealed record Address(string City);
                public ValueTask<Result<Response>> HandleAsync(Query request, CancellationToken ct) => default;
            }

        """;

    [Fact]
    public async Task ARequestAndAResponseNoContextLists_AreEachReported() {
        var diagnostics = await AnalyzeAsync(Usings + "namespace Sample {\n" + GetClient +
            """
                public sealed record Other(int Id);

                [JsonSerializable(typeof(Other))]
                public sealed partial class ClientsJsonContext : JsonSerializerContext;
            }
            """);

        var reported = diagnostics.Where(d => d.Id == "ELRPC016").ToList();
        reported.Should().HaveCount(2);
        // A suggestion by default: the declaring assembly cannot see which transports its host maps.
        reported.Should().OnlyContain(d => d.Severity == DiagnosticSeverity.Info);
        reported.Select(d => d.GetMessage()).Should().Contain(m =>
                m.Contains("'GetClient' has the request type 'GetClient.Query'")
                && m.Contains("[JsonSerializable(typeof(GetClient.Query))]"))
            .And.Contain(m => m.Contains("response type 'GetClient.Response'"));
    }

    [Fact]
    public async Task ListedTypes_AreNotReported() {
        var diagnostics = await AnalyzeAsync(Usings + "namespace Sample {\n" + GetClient +
            """
                [JsonSerializable(typeof(GetClient.Query), TypeInfoPropertyName = "GetClientQuery")]
                [JsonSerializable(typeof(GetClient.Response), TypeInfoPropertyName = "GetClientResponse")]
                public sealed partial class ClientsJsonContext : JsonSerializerContext;
            }
            """);

        diagnostics.Should().NotContain(d => d.Id == "ELRPC016");
    }

    [Theory]
    [InlineData("List<GetClient.Response>")]
    [InlineData("GetClient.Response[]")]
    [InlineData("Envelope")]
    [InlineData("Base")]
    public async Task AResponseAListedTypeReaches_IsNotReported(string listed) {
        var diagnostics = await AnalyzeAsync(Usings + "namespace Sample {\n" + GetClient +
            $$"""
                public sealed record Envelope(GetClient.Response? Item);

                [JsonDerivedType(typeof(Derived), "derived")]
                public abstract record Base;
                public sealed record Derived(IReadOnlyList<GetClient.Response> Items) : Base;

                [JsonSerializable(typeof(GetClient.Query))]
                [JsonSerializable(typeof({{listed}}))]
                public sealed partial class ClientsJsonContext : JsonSerializerContext;
            }
            """);

        diagnostics.Should().NotContain(d => d.Id == "ELRPC016");
    }

    [Fact]
    public async Task AnAssemblyWithoutAContext_IsNotReported() {
        var diagnostics = await AnalyzeAsync(Usings + "namespace Sample {\n" + GetClient + "}");

        diagnostics.Should().NotContain(d => d.Id == "ELRPC016");
    }

    [Fact]
    public async Task TypesOfAnotherAssembly_AndAHandlerOnNoTransport_AreNotReported() {
        var diagnostics = await AnalyzeAsync(Usings +
            """
            namespace Sample {
                public sealed record Ping : ICommand;
                public sealed record Local(int Id) : IQuery;

                [Handler("ping")]
                public sealed class PingHandler : IHandler<Ping, Result<Unit>> {
                    public ValueTask<Result<Unit>> HandleAsync(Ping request, CancellationToken ct) => default;
                }

                [Handler("ids")]
                public sealed class IdsHandler : IHandler<Ping, Result<IReadOnlyList<int>>> {
                    public ValueTask<Result<IReadOnlyList<int>>> HandleAsync(Ping request, CancellationToken ct) => default;
                }

                [Handler("local", Transports = 0)]
                public sealed class InProcessOnly : IHandler<Local, Result<Unit>> {
                    public ValueTask<Result<Unit>> HandleAsync(Local request, CancellationToken ct) => default;
                }

                public sealed class NotExposed : IHandler<Local, Result<Unit>> {
                    public ValueTask<Result<Unit>> HandleAsync(Local request, CancellationToken ct) => default;
                }

                [JsonSerializable(typeof(Ping))]
                public sealed partial class SampleJsonContext : JsonSerializerContext;
            }
            """);

        diagnostics.Should().NotContain(d => d.Id == "ELRPC016");
    }

    private static async Task<ImmutableArray<Diagnostic>> AnalyzeAsync(string source) {
        var compilation = CSharpCompilation.Create(
            "JsonContextCoverageAnalyzerTests",
            [CSharpSyntaxTree.ParseText(source, new CSharpParseOptions(LanguageVersion.Preview))],
            CreateMetadataReferences(),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        // The context is incomplete until System.Text.Json's generator adds its other half, which does not run here
        // (CS0534, CS7036); every other error is a mistake in the test source.
        compilation.GetDiagnostics(TestContext.Current.CancellationToken)
            .Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error && diagnostic.Id is not ("CS0534" or "CS7036"))
            .Should().BeEmpty();

        return await compilation
            .WithAnalyzers(ImmutableArray.Create<DiagnosticAnalyzer>(new JsonContextCoverageAnalyzer()))
            .GetAnalyzerDiagnosticsAsync(TestContext.Current.CancellationToken);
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
