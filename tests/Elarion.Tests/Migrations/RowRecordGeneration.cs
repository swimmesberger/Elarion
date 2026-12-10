using AwesomeAssertions;
using Elarion.Migrations;
using Elarion.Sql.Generators;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace Elarion.Tests.Migrations;

/// <summary>
/// Runs the SQL generator over a row record from a statement for the end-to-end test of <c>db snapshot</c>: the texts
/// it registers, and the compilation with the properties it writes from a snapshot <c>db snapshot</c> wrote.
/// </summary>
internal static class RowRecordGeneration {
    private static readonly CSharpParseOptions ParseOptions = new(LanguageVersion.Preview);

    /// <summary>The statements the generator registers for a project with a PostgreSQL snapshot that describes none yet.</summary>
    public static IReadOnlyList<string> RegisteredStatements(string source) {
        var empty = new SchemaSnapshot { Provider = "postgresql", DefaultSchema = "public", Statements = [] };
        var result = Driver(empty.ToJson()).RunGenerators(Compilation(source)).GetRunResult();
        var catalog = result.GeneratedTrees.Single(tree => tree.FilePath.EndsWith("ElarionSqlStatements.g.cs", StringComparison.Ordinal));
        return [
            .. catalog.GetRoot().DescendantNodes().OfType<LiteralExpressionSyntax>()
                .Where(literal => literal.IsKind(SyntaxKind.StringLiteralExpression))
                .Select(literal => literal.Token.ValueText)
        ];
    }

    /// <summary>The errors of the compilation with the generated code, and that code.</summary>
    public static (IReadOnlyList<Diagnostic> Errors, string Generated) Compile(string source, string snapshot) {
        var driver = Driver(snapshot).RunGeneratorsAndUpdateCompilation(Compilation(source), out var output, out var diagnostics);
        diagnostics.Should().BeEmpty();
        var generated = string.Join("\n", driver.GetRunResult().GeneratedTrees.Select(tree => tree.GetText().ToString()));
        return ([.. output.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error)], generated);
    }

    private static GeneratorDriver Driver(string snapshot) {
        return CSharpGeneratorDriver.Create([new SqlRecordMapperGenerator().AsSourceGenerator()],
            [new InMemoryText("/app/" + SchemaSnapshot.FileName, snapshot)], ParseOptions);
    }

    private static CSharpCompilation Compilation(string source) {
        var trustedPlatformAssemblies = (string?)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES");
        trustedPlatformAssemblies.Should().NotBeNull();
        return CSharpCompilation.Create(
            "RowRecordGeneration",
            [CSharpSyntaxTree.ParseText(source, ParseOptions)],
            [
                .. trustedPlatformAssemblies!.Split(Path.PathSeparator).Select(path => SharedMetadataReferences.FromFile(path)),
                SharedMetadataReferences.FromFile(typeof(Sql.SqlRecordAttribute).Assembly.Location),
                SharedMetadataReferences.FromFile(typeof(Elarion.Paging.SortKeySet).Assembly.Location),
                SharedMetadataReferences.FromFile(typeof(Elarion.Abstractions.AppError).Assembly.Location)
            ],
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));
    }

    private sealed class InMemoryText(string path, string text) : AdditionalText {
        public override string Path => path;

        public override SourceText GetText(CancellationToken cancellationToken = default) {
            return SourceText.From(text);
        }
    }
}
