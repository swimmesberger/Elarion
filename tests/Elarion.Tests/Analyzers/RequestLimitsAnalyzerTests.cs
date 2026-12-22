using System.Collections.Immutable;
using AwesomeAssertions;
using Elarion.Generators;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Xunit;

namespace Elarion.Tests.Analyzers;

/// <summary><c>[RequestLimits]</c> that limits nothing is reported (spec 0066 FR-007).</summary>
public sealed class RequestLimitsAnalyzerTests {
    [Theory]
    [InlineData("[RequestLimits, HttpEndpoint(\"a\")]", "string Text", "ELHTTP010")]
    [InlineData("[RequestLimits(MaxBytes = 0), HttpEndpoint(\"a\")]", "string Text", "ELHTTP010")]
    [InlineData("[RequestLimits(MaxBytes = -1), Operation]", "string Text", "ELHTTP010")]
    [InlineData("[RequestLimits(MaxBytes = 1)]", "string Text", "ELHTTP011")]
    [InlineData("[RequestLimits(MaxBytes = 1), Operation(Transports = OperationTransports.Mcp)]", "string Text", "ELHTTP011")]
    [InlineData("[RequestLimits(MaxBytes = 1), HttpEndpoint(HttpVerb.Get, \"a\")]", "string Text", "ELHTTP011")]
    [InlineData("[RequestLimits(MaxBytes = 1), HttpEndpoint(\"a\")]", "string Text", null)]
    [InlineData("[RequestLimits(MaxBytes = 1), HttpEndpoint(\"a\")]", "Microsoft.AspNetCore.Http.IFormFile File", null)]
    [InlineData("[RequestLimits(MaxBytes = 1), HttpEndpoint(HttpVerb.Get, \"a\"), Operation]", "string Text", null)]
    public async Task Spec0066_FR007_ALimitNothingEnforces_IsReported(string attributes, string member, string? expected) {
        var source =
            $$"""
              using System.Threading;
              using System.Threading.Tasks;
              using Elarion.Abstractions;

              {{attributes}}
              public sealed class Import : IHandler<Import.Command, Result<int>> {
                  public sealed record Command({{member}}) : ICommand;
                  public ValueTask<Result<int>> HandleAsync(Command request, CancellationToken ct) => default;
              }

              [RequestLimits(MaxBytes = 1)]
              public abstract class ImportBase;
              """;

        var diagnostics = await AnalyzeAsync(source);

        diagnostics.Select(static d => d.Id).Should().BeEquivalentTo(expected is null ? [] : new[] { expected });
        diagnostics.Should().OnlyContain(static d => d.Location.IsInSource);
    }

    private static async Task<ImmutableArray<Diagnostic>> AnalyzeAsync(string source) {
        var ct = TestContext.Current.CancellationToken;
        var compilation = CSharpCompilation.Create(
            "RequestLimitsAnalyzerTests",
            [CSharpSyntaxTree.ParseText(source, new CSharpParseOptions(LanguageVersion.Preview), cancellationToken: ct)],
            ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
            .Select(static path => SharedMetadataReferences.FromFile(path)),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        compilation.GetDiagnostics(ct).Where(static d => d.Severity == DiagnosticSeverity.Error).Should().BeEmpty();
        return await compilation.WithAnalyzers([new RequestLimitsAnalyzer()]).GetAnalyzerDiagnosticsAsync(ct);
    }
}
