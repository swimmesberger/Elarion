using System.Collections.Immutable;
using AwesomeAssertions;
using Elarion.Sql.Generators;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Xunit;

namespace Elarion.Tests.Analyzers;

/// <summary>
/// Covers ELSQL079 (<see cref="SqlBatchNotRunAnalyzer"/>): a statement batch a member creates and neither runs, returns
/// nor passes on.
/// </summary>
public sealed class SqlBatchNotRunAnalyzerTests {
    private const string Preamble =
        """
        using System;
        using System.Threading;
        using System.Threading.Tasks;
        using Elarion.Sql;

        namespace Sample;

        public static class Handlers {
            private static SqlBatch? _kept;
            private static void Add(SqlBatch batch) { }
            [SqlQuery("DELETE FROM t WHERE id = @id")]
            private static SqlBatchResult<int> Delete(this SqlBatch batch, int id) => null!;

        """;

    [Theory]
    [InlineData("var batch = db.CreateBatch();")]
    [InlineData("""var batch = db.CreateBatch(); batch.Execute($"DELETE FROM t");""")]
    [InlineData("""SqlBatch batch = db.CreateBatch(); var count = batch.QueryValue<long>($"SELECT 1"); Console.WriteLine(count.Value);""")]
    [InlineData("""var batch = db.CreateBatch(); foreach (var id in new[] { 1, 2 }) batch.Execute($"DELETE FROM t WHERE id = {id}");""")]
    [InlineData("""var batch = db.CreateBatch(); batch.Execute($"DELETE FROM t"); Console.WriteLine(batch.Failed);""")]
    [InlineData("""db.CreateBatch().Execute($"DELETE FROM t");""")]
    [InlineData("db.CreateBatch();")]
    // A declared query adds its statement to the batch it is passed (FR-022).
    [InlineData("var batch = db.CreateBatch(); Delete(batch, 1);")]
    [InlineData("var batch = db.CreateBatch(); batch.Delete(1);")]
    [InlineData("Delete(db.CreateBatch(), 1);")]
    public async Task Flags_ABatchThatIsNeverRun(string body) {
        var flagged = (await AnalyzeAsync(body)).Should().ContainSingle().Subject;

        flagged.Id.Should().Be("ELSQL079");
        flagged.Severity.Should().Be(DiagnosticSeverity.Warning);
        flagged.GetMessage().Should().Contain("RunAsync");
        flagged.Location.SourceTree!.GetText(TestContext.Current.CancellationToken)
            .ToString(flagged.Location.SourceSpan).Should().Be("db.CreateBatch()");
    }

    [Theory]
    [InlineData("""var batch = db.CreateBatch(); batch.Execute($"DELETE FROM t"); await batch.RunAsync(ct);""")]
    [InlineData("""var batch = db.CreateBatch(); if (ct.CanBeCanceled) await batch.RunAsync(ct);""")]
    [InlineData("""var batch = db.CreateBatch(); Func<Task> run = () => batch.RunAsync(ct); await run();""")]
    [InlineData("""var batch = db.CreateBatch(); await Run(); async Task Run() { await batch.RunAsync(ct); }""")]
    [InlineData("var batch = db.CreateBatch(); Add(batch);")]
    [InlineData("var batch = db.CreateBatch(); batch.Delete(1); await batch.RunAsync(ct);")]
    [InlineData("var batch = db.CreateBatch(); _kept = batch;")]
    [InlineData("_kept = db.CreateBatch();")]
    [InlineData("Add(db.CreateBatch());")]
    [InlineData("await db.CreateBatch().RunAsync(ct);")]
    public async Task Ignores_ABatchThatRuns_OrLeavesTheMembersSight(string body) {
        (await AnalyzeAsync(body)).Should().BeEmpty();
    }

    [Fact]
    public async Task Ignores_ABatchThatIsReturned() {
        (await AnalyzeAsync("await Task.CompletedTask;",
            """
            public static SqlBatch Arrow(ISqlSession db) => db.CreateBatch();

            public static SqlBatch Local(ISqlSession db) {
                var batch = db.CreateBatch();
                batch.Execute($"DELETE FROM t");
                return batch;
            }
            """)).Should().BeEmpty();
    }

    private static async Task<ImmutableArray<Diagnostic>> AnalyzeAsync(string body, string members = "") {
        var source = "#nullable enable\n" + Preamble
            + "public static async Task Handle(ISqlSession db, CancellationToken ct) {\n" + body + "\n}\n" + members + "\n}\n";
        var syntaxTree = CSharpSyntaxTree.ParseText(source, new CSharpParseOptions(LanguageVersion.Preview));
        var compilation = CSharpCompilation.Create("SqlBatchNotRunAnalyzerTests", [syntaxTree], CreateMetadataReferences(),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        compilation.GetDiagnostics(TestContext.Current.CancellationToken)
            .Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)
            .Should().BeEmpty();

        return await compilation.WithAnalyzers(ImmutableArray.Create<DiagnosticAnalyzer>(new SqlBatchNotRunAnalyzer()))
            .GetAnalyzerDiagnosticsAsync(TestContext.Current.CancellationToken);
    }

    private static IReadOnlyList<MetadataReference> CreateMetadataReferences() {
        return ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
            .Split(Path.PathSeparator)
            .Select(path => SharedMetadataReferences.FromFile(path))
            .ToArray();
    }
}
