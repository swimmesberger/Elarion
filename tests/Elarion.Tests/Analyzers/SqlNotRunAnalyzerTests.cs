using System.Collections.Immutable;
using AwesomeAssertions;
using Elarion.Sql.Generators;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Xunit;

namespace Elarion.Tests.Analyzers;

/// <summary>
/// Covers ELSQL079 (<see cref="SqlNotRunAnalyzer"/>): a statement batch a member creates, and a declared query
/// it calls, that it neither runs, returns nor passes on.
/// </summary>
public sealed class SqlNotRunAnalyzerTests {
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
            private static SqlQuery<int> Delete(int id) => default;
            private static void Keep(SqlQuery<int> query) { }

        """;

    [Theory]
    [InlineData("var batch = db.CreateBatch();")]
    [InlineData("""var batch = db.CreateBatch(); batch.Execute($"DELETE FROM t");""")]
    [InlineData("""SqlBatch batch = db.CreateBatch(); var count = batch.QueryValue<long>($"SELECT 1"); Console.WriteLine(count.Value);""")]
    [InlineData("""var batch = db.CreateBatch(); foreach (var id in new[] { 1, 2 }) batch.Execute($"DELETE FROM t WHERE id = {id}");""")]
    [InlineData("""var batch = db.CreateBatch(); batch.Execute($"DELETE FROM t"); Console.WriteLine(batch.Failed);""")]
    [InlineData("""db.CreateBatch().Execute($"DELETE FROM t");""")]
    [InlineData("db.CreateBatch();")]
    // Adding a declared query runs it no more than adding a statement does.
    [InlineData("var batch = db.CreateBatch(); batch.Add(Delete(1));")]
    [InlineData("db.CreateBatch().Add(Delete(1));")]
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
    [InlineData("var batch = db.CreateBatch(); batch.Add(Delete(1)); await batch.RunAsync(ct);")]
    [InlineData("var batch = db.CreateBatch(); _kept = batch;")]
    [InlineData("_kept = db.CreateBatch();")]
    [InlineData("Add(db.CreateBatch());")]
    [InlineData("await db.CreateBatch().RunAsync(ct);")]
    public async Task Ignores_ABatchThatRuns_OrLeavesTheMembersSight(string body) {
        (await AnalyzeAsync(body)).Should().BeEmpty();
    }

    [Theory]
    [InlineData("Delete(1);", "Delete(1)")]
    [InlineData("Handlers.Delete(1);", "Handlers.Delete(1)")]
    [InlineData("var delete = Delete(1);", "Delete(1)")]
    [InlineData("SqlQuery<int> delete = (Delete(1));", "Delete(1)")]
    [InlineData("foreach (var id in new[] { 1, 2 }) Delete(id);", "Delete(id)")]
    public async Task Flags_ADeclaredQueryThatIsNeverRun(string body, string call) {
        var flagged = (await AnalyzeAsync(body)).Should().ContainSingle().Subject;

        flagged.Id.Should().Be("ELSQL079");
        flagged.Severity.Should().Be(DiagnosticSeverity.Warning);
        flagged.GetMessage().Should().Contain("'Delete'").And.Contain("db.RunAsync(Delete(");
        flagged.Location.SourceTree!.GetText(TestContext.Current.CancellationToken)
            .ToString(flagged.Location.SourceSpan).Should().Be(call);
    }

    [Theory]
    [InlineData("await db.RunAsync(Delete(1), ct);")]
    [InlineData("var delete = Delete(1); await db.RunAsync(delete, ct);")]
    [InlineData("var batch = db.CreateBatch(); var delete = Delete(1); batch.Add(delete); await batch.RunAsync(ct);")]
    [InlineData("var delete = Delete(1); Keep(delete);")]
    [InlineData("Keep(Delete(1));")]
    [InlineData("Func<SqlQuery<int>> delete = () => Delete(1); await db.RunAsync(delete(), ct);")]
    [InlineData("_ = Delete(1);")]
    public async Task Ignores_ADeclaredQueryThatRuns_OrLeavesTheMembersSight(string body) {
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
        var compilation = CSharpCompilation.Create("SqlNotRunAnalyzerTests", [syntaxTree], CreateMetadataReferences(),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        compilation.GetDiagnostics(TestContext.Current.CancellationToken)
            .Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)
            .Should().BeEmpty();

        return await compilation.WithAnalyzers(ImmutableArray.Create<DiagnosticAnalyzer>(new SqlNotRunAnalyzer()))
            .GetAnalyzerDiagnosticsAsync(TestContext.Current.CancellationToken);
    }

    private static IReadOnlyList<MetadataReference> CreateMetadataReferences() {
        return ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
            .Split(Path.PathSeparator)
            .Select(path => SharedMetadataReferences.FromFile(path))
            .ToArray();
    }
}
