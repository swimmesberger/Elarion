using System.Collections.Immutable;
using AwesomeAssertions;
using Elarion.Abstractions.Generators;
using Elarion.Generators;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Xunit;

namespace Elarion.Tests.Analyzers;

/// <summary>
/// ELRPC032 (ADR-0210): a <c>switch</c> statement over a result with declared errors that leaves a case without a
/// section is an error, because the compiler checks only a <c>switch</c> expression.
/// </summary>
public sealed class ResultSwitchAnalyzerTests {
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // One method per test: its body is the switch under test over `result`, a Result<Order, NotFound, Closed>.
    private static string Source(string body) {
        return $$"""
                 using Elarion.Abstractions;

                 namespace Sample {
                     public sealed record Order(int Id);

                     [DeclaredError("orders.not_found", ErrorKind.NotFound)]
                     public sealed partial record NotFound(int Id);

                     [DeclaredError("orders.closed", ErrorKind.Conflict)]
                     public sealed partial record Closed;

                     public static class Reads {
                         public static string Read(Result<Order, NotFound, Closed> result) {
                             {{body}}
                             return "none";
                         }
                     }
                 }
                 """;
    }

    [Fact]
    public async Task ASwitchWithASectionForEveryCase_IsNotReported() {
        var diagnostics = await AnalyzeAsync(Source(
            """
            switch (result) {
                case Order order: return "order";
                case NotFound missing: return "missing";
                case Closed: return "closed";
                case AppError error: return error.Code;
            }
            """));

        diagnostics.Should().BeEmpty();
    }

    [Fact]
    public async Task AMissingDeclaredError_IsAnError_ThatNamesItAtTheSwitch() {
        var diagnostics = await AnalyzeAsync(Source(
            """
            switch (result) {
                case Order order: return "order";
                case NotFound missing: return "missing";
                case AppError error: return error.Code;
            }
            """));

        var diagnostic = diagnostics.Should().ContainSingle().Subject;
        diagnostic.Id.Should().Be("ELRPC032");
        diagnostic.Severity.Should().Be(DiagnosticSeverity.Error);
        diagnostic.GetMessage().Should().Be(
            "The switch over 'Result<Order, NotFound, Closed>' has no section for 'Closed'; add one for each case, or a "
            + "default section that does more than throw");
        diagnostic.Location.SourceTree!.GetText(Ct).ToString(diagnostic.Location.SourceSpan).Should().Be("switch");
    }

    [Fact]
    public async Task TheValueAndAppError_AreCasesToo() {
        var diagnostics = await AnalyzeAsync(Source(
            """
            switch (result) {
                case NotFound missing: return "missing";
                case Closed: return "closed";
            }
            """));

        diagnostics.Should().ContainSingle().Which.GetMessage().Should().Contain("no section for 'Order', 'AppError';");
    }

    [Theory]
    [InlineData("default: throw new System.InvalidOperationException();")]
    [InlineData("default: { throw new System.InvalidOperationException(); }")]
    public async Task ADefaultThatOnlyThrows_DoesNotHandleTheRemainingCases(string @default) {
        // Every other section returns, so the compiler asks for this section (CS0161); it decides nothing about a case.
        var diagnostics = await AnalyzeAsync(Source(
            $$"""
              switch (result) {
                  case Order order: return "order";
                  case AppError error: return error.Code;
                  {{@default}}
              }
              """));

        diagnostics.Should().ContainSingle().Which.GetMessage().Should().Contain("no section for 'NotFound', 'Closed';");
    }

    [Theory]
    [InlineData("default: return \"other\";")]
    [InlineData("default: break;")]
    [InlineData("case NotFound: default: return \"other\";")]
    public async Task ADefaultThatDoesMoreThanThrow_HandlesTheRemainingCases(string @default) {
        var diagnostics = await AnalyzeAsync(Source(
            $$"""
              switch (result) {
                  case Order order: return "order";
                  {{@default}}
              }
              """));

        diagnostics.Should().BeEmpty();
    }

    [Theory]
    // Every value of the case matches: its type, a type it converts to, an empty property pattern, or one side of an or.
    [InlineData("case NotFound: return \"a\"; case Closed closed: return \"b\";", "")]
    [InlineData("case NotFound or Closed: return \"a\";", "")]
    [InlineData("case (NotFound { }): return \"a\"; case Closed { } closed: return \"b\";", "")]
    [InlineData("case object other: return \"a\";", "")]
    [InlineData("case var other: return \"a\";", "")]
    [InlineData("case { } other: return \"a\";", "")]
    // Not a type no value of the case can have: both declared errors are sealed records, so neither is an Order.
    [InlineData("case not Order: return \"a\";", "")]
    [InlineData("case not (NotFound): return \"a\";", "'NotFound'")]
    // A sealed case that does not implement an interface can never be one.
    [InlineData("case not System.IDisposable: return \"a\";", "")]
    // Only some values of the case match: a guard, or a pattern on a member.
    [InlineData("case NotFound missing when missing.Id > 0: return \"a\"; case Closed: return \"b\";", "'NotFound'")]
    [InlineData("case NotFound { Id: 1 }: return \"a\"; case Closed: return \"b\";", "'NotFound'")]
    [InlineData("case NotFound(1): return \"a\"; case Closed: return \"b\";", "'NotFound'")]
    public async Task ACaseIsHandled_OnlyByAPatternEveryValueOfItMatches(string sections, string missing) {
        var diagnostics = await AnalyzeAsync(Source(
            $$"""
              switch (result) {
                  case Order order: return "order";
                  case AppError error: return error.Code;
                  {{sections}}
              }
              """));

        if (missing.Length == 0)
            diagnostics.Should().BeEmpty();
        else
            diagnostics.Should().ContainSingle().Which.GetMessage().Should().Contain($"no section for {missing};");
    }

    [Fact]
    public async Task ASwitchOverAnotherType_IsNotThisRules() {
        var diagnostics = await AnalyzeAsync(
            """
            using Elarion.Abstractions;

            namespace Sample {
                public enum Colour { Red, Green }

                public static class Reads {
                    public static string Read(Result<int> plain, Colour colour, object any) {
                        switch (plain.IsSuccess) { case true: return "ok"; }
                        switch (colour) { case Colour.Red: return "red"; }
                        switch (any) { case string text: return text; }
                        return "none";
                    }
                }
            }
            """);

        diagnostics.Should().BeEmpty();
    }

    private static async Task<ImmutableArray<Diagnostic>> AnalyzeAsync(string source) {
        var parseOptions = new CSharpParseOptions(LanguageVersion.Preview);
        var compilation = CSharpCompilation.Create(
            "ResultSwitchAnalyzerTests",
            [CSharpSyntaxTree.ParseText(source, parseOptions, cancellationToken: Ct)],
            ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
                .Split(Path.PathSeparator)
                .Select(path => (MetadataReference)SharedMetadataReferences.FromFile(path)),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        // The declared errors get their members as in an application. The compilation is not asserted free of errors:
        // the tests compile with the generators' Roslyn floor, which predates the union patterns of C# 15, and the
        // rule reads the sections' types, which bind either way.
        CSharpGeneratorDriver.Create(new DeclaredErrorGenerator())
            .WithUpdatedParseOptions(parseOptions)
            .RunGeneratorsAndUpdateCompilation(compilation, out var output, out _, Ct);

        var withAnalyzers = output.WithAnalyzers(ImmutableArray.Create<DiagnosticAnalyzer>(new ResultSwitchAnalyzer()));
        return await withAnalyzers.GetAnalyzerDiagnosticsAsync(Ct);
    }
}
