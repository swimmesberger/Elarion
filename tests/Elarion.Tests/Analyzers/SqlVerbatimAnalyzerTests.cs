using System.Collections.Immutable;
using AwesomeAssertions;
using Elarion.Sql.Generators;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Xunit;

namespace Elarion.Tests.Analyzers;

/// <summary>
/// Covers ELSQL042 (<see cref="SqlVerbatimAnalyzer"/>, spec 0032): text that is not a compile-time constant spliced into
/// SQL through <c>SqlStatement.Verbatim</c> or a hand-made <c>SqlColumn&lt;TRecord&gt;</c> is reported, a constant is
/// not, and a suppression with a justification allows it in its scope.
/// </summary>
public sealed class SqlVerbatimAnalyzerTests {
    private const string Preamble =
        """
        using System;
        using System.Diagnostics.CodeAnalysis;
        using Elarion.Sql;

        namespace Sample;

        public sealed class Row;

        public static class Queries {
            private const string Table = "orders";

        """;

    [Fact]
    public async Task VerbatimOfAValue_IsReported() {
        var diagnostics = await AnalyzeAsync(
            """
                public static SqlStatement Sort(string column) => SqlStatement.Verbatim(column);
            """);

        var diagnostic = diagnostics.Should().ContainSingle(d => d.Id == "ELSQL042").Which;
        diagnostic.Severity.Should().Be(DiagnosticSeverity.Warning);
        diagnostic.GetMessage().Should().Contain("SqlStatement.Verbatim");
        Spanned(diagnostic).Should().Be("column");
    }

    [Fact]
    public async Task AHandMadeColumnTokenOfAValue_IsReported() {
        var diagnostics = await AnalyzeAsync(
            """
                public static SqlColumn<Row> Column(string name) => new(Table, name);
            """);

        diagnostics.Where(d => d.Id == "ELSQL042").Should().ContainSingle()
            .Which.GetMessage().Should().Contain("new SqlColumn<Row>");
    }

    [Fact]
    public async Task Constants_AreNotReported() {
        var diagnostics = await AnalyzeAsync(
            """
                private const string Column = "created_at";
                public static SqlStatement Literal() => SqlStatement.Verbatim("SET LOCAL lock_timeout TO DEFAULT");
                public static SqlStatement Constant() => SqlStatement.Verbatim(Table);
                public static SqlStatement Interpolated() => SqlStatement.Verbatim($"{Table}.{Column}");
                public static SqlColumn<Row> Token() => new(Table, Column);
            """);

        diagnostics.Where(d => d.Id == "ELSQL042").Should().BeEmpty();
    }

    [Fact]
    public async Task ASuppressionWithAJustification_AllowsItInItsScope() {
        var diagnostics = await AnalyzeAsync(
            """
                [SuppressMessage("Elarion.Sql", "ELSQL042", Justification = "The schema name comes from configuration.")]
                public static SqlStatement Schema(string schema) => SqlStatement.Verbatim(schema);

                public static SqlStatement Other(string text) => SqlStatement.Verbatim(text);
            """);

        diagnostics.Where(d => d.Id == "ELSQL042").Should().HaveCount(2);
        var reported = diagnostics.Should().ContainSingle(d => d.Id == "ELSQL042" && !d.IsSuppressed).Which;
        Spanned(reported).Should().Be("text");
    }

    private static string Spanned(Diagnostic diagnostic) {
        return diagnostic.Location.SourceTree!.ToString().Substring(diagnostic.Location.SourceSpan.Start, diagnostic.Location.SourceSpan.Length);
    }

    private static async Task<ImmutableArray<Diagnostic>> AnalyzeAsync(string members) {
        var source = Preamble + members + "\n}\n";
        var parseOptions = new CSharpParseOptions(LanguageVersion.Preview);
        var syntaxTree = CSharpSyntaxTree.ParseText(source, parseOptions);
        var compilation = CSharpCompilation.Create(
            "SqlVerbatimAnalyzerTests",
            [syntaxTree],
            CreateMetadataReferences(),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        compilation.GetDiagnostics(TestContext.Current.CancellationToken)
            .Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)
            .Should().BeEmpty();

        var withAnalyzers = compilation.WithAnalyzers(
            ImmutableArray.Create<DiagnosticAnalyzer>(new SqlVerbatimAnalyzer()),
            new CompilationWithAnalyzersOptions(new AnalyzerOptions([]), null, true, false, reportSuppressedDiagnostics: true));
        return await withAnalyzers.GetAnalyzerDiagnosticsAsync(TestContext.Current.CancellationToken);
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
