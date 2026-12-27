using AwesomeAssertions;
using Elarion.Generators;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Xunit;

namespace Elarion.Tests.Analyzers;

/// <summary><c>[RateLimit]</c> without a policy is a build error (spec 0137, FR-002).</summary>
public sealed class RateLimitAnalyzerTests {
    [Theory]
    [InlineData("[RateLimit(\"\")]", "ELRATE001")]
    [InlineData("[RateLimit(\"  \")]", "ELRATE001")]
    [InlineData("[RateLimit(null!)]", "ELRATE001")]
    [InlineData("[RateLimit(\"pairing\")]", null)]
    public async Task Spec0137_FR002_ARateLimitWithoutAPolicy_IsReported(string attribute, string? expected) {
        var ct = TestContext.Current.CancellationToken;
        var source =
            $$"""
              using System.Threading;
              using System.Threading.Tasks;
              using Elarion.Abstractions;

              [Operation]
              {{attribute}}
              public sealed class Pair : IHandler<Pair.Command, Result<int>> {
                  public sealed record Command : ICommand;
                  public ValueTask<Result<int>> HandleAsync(Command request, CancellationToken ct) => default;
              }
              """;
        var compilation = CSharpCompilation.Create(
            "RateLimitAnalyzerTests",
            [CSharpSyntaxTree.ParseText(source, new CSharpParseOptions(LanguageVersion.Preview), cancellationToken: ct)],
            ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
            .Select(static path => SharedMetadataReferences.FromFile(path)),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        compilation.GetDiagnostics(ct).Where(static d => d.Severity == DiagnosticSeverity.Error).Should().BeEmpty();

        var diagnostics = await compilation.WithAnalyzers([new RateLimitAnalyzer()]).GetAnalyzerDiagnosticsAsync(ct);

        diagnostics.Select(static d => d.Id).Should().BeEquivalentTo(expected is null ? [] : new[] { expected });
        diagnostics.Should().OnlyContain(static d => d.Location.IsInSource);
    }
}
