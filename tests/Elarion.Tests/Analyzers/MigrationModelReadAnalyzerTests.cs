using System.Collections.Immutable;
using AwesomeAssertions;
using Elarion.EntityFrameworkCore.Generators;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Xunit;

namespace Elarion.Tests.Analyzers;

/// <summary>
/// Covers ELEFC003 and ELEFC004 (<see cref="MigrationModelReadAnalyzer"/>): a data operation without column
/// types and a column operation without a store type are reported as Info, while the shapes
/// <c>dotnet ef migrations add</c> writes, raw SQL and look-alike methods stay quiet.
/// </summary>
public sealed class MigrationModelReadAnalyzerTests {
    private const string Preamble =
        """
        using System;
        using Microsoft.EntityFrameworkCore.Migrations;

        namespace Sample;

        public sealed class SampleMigration : Migration {
            protected override void Up(MigrationBuilder migrationBuilder) {

        """;

    [Theory]
    [InlineData("""migrationBuilder.InsertData("items", "id", 1);""", "InsertData", "columnTypes")]
    [InlineData("""migrationBuilder.InsertData("items", new[] { "id", "name" }, new object[] { 1, "a" });""", "InsertData", "columnTypes")]
    [InlineData("""migrationBuilder.InsertData(table: "items", columns: new[] { "id" }, values: new object[,] { { 1 }, { 2 } });""", "InsertData", "columnTypes")]
    [InlineData("""migrationBuilder.UpdateData("items", "id", 1, "name", "b");""", "UpdateData", "keyColumnTypes")]
    [InlineData("""migrationBuilder.DeleteData("items", "id", 1);""", "DeleteData", "keyColumnTypes")]
    public async Task Flags_ADataOperationWithoutColumnTypes(string statement, string method, string suggested) {
        var diagnostics = await AnalyzeAsync(statement);

        var flagged = diagnostics.Should().ContainSingle().Subject;
        flagged.Id.Should().Be("ELEFC003");
        flagged.Severity.Should().Be(DiagnosticSeverity.Info);
        flagged.Descriptor.Category.Should().Be("Elarion.EntityFrameworkCore");
        flagged.GetMessage().Should().StartWith($"'{method}' without column types").And.Contain($"'{suggested}'");
        flagged.Location.SourceTree!.GetText(TestContext.Current.CancellationToken)
            .ToString(flagged.Location.SourceSpan).Should().Be(method);
    }

    [Theory]
    [InlineData("""migrationBuilder.AddColumn<string>("name", "items");""", "AddColumn", "type")]
    [InlineData("""migrationBuilder.AddColumn<string>("name", "items", type: null, nullable: true);""", "AddColumn", "type")]
    [InlineData("""migrationBuilder.AlterColumn<string>("name", "items", oldClrType: typeof(string), oldType: "text");""", "AlterColumn", "type")]
    [InlineData("""migrationBuilder.AlterColumn<string>("name", "items", type: "text");""", "AlterColumn", "oldType")]
    [InlineData("""migrationBuilder.CreateTable("items", table => new { id = table.Column<int>(nullable: false) });""", "Column", "type")]
    public async Task Flags_AColumnOperationWithoutAStoreType(string statement, string method, string argument) {
        var diagnostics = await AnalyzeAsync(statement);

        var flagged = diagnostics.Should().ContainSingle().Subject;
        flagged.Id.Should().Be("ELEFC004");
        flagged.Severity.Should().Be(DiagnosticSeverity.Info);
        flagged.GetMessage().Should().StartWith($"'{method}' without '{argument}:'");
    }

    [Fact]
    public async Task Flags_BothMissingStoreTypesOfAnAlteredColumn() {
        var diagnostics = await AnalyzeAsync("""migrationBuilder.AlterColumn<string>("name", "items");""");

        diagnostics.Select(d => d.GetMessage()).Should().HaveCount(2)
            .And.ContainSingle(m => m.StartsWith("'AlterColumn' without 'type:'"))
            .And.ContainSingle(m => m.StartsWith("'AlterColumn' without 'oldType:'"));
    }

    [Fact]
    public async Task Ignores_TheOperationsAScaffoldedMigrationWrites() {
        var diagnostics = await AnalyzeAsync(
            """
            migrationBuilder.CreateTable(
                name: "items",
                columns: table => new {
                    id = table.Column<int>(type: "integer", nullable: false),
                    name = table.Column<string>(type: "text", nullable: false),
                },
                constraints: table => table.PrimaryKey("PK_items", x => x.id));
            migrationBuilder.AddColumn<string>(name: "note", table: "items", type: "text", nullable: true);
            migrationBuilder.AlterColumn<string>(
                name: "name", table: "items", type: "character varying(200)", nullable: false,
                oldClrType: typeof(string), oldType: "text");
            migrationBuilder.DropColumn(name: "note", table: "items");
            migrationBuilder.CreateIndex(name: "IX_items_name", table: "items", column: "name");
            """);

        diagnostics.Should().BeEmpty();
    }

    [Fact]
    public async Task Ignores_DataOperationsThatStateTheirColumnTypesAndRawSql() {
        var diagnostics = await AnalyzeAsync(
            """
            migrationBuilder.InsertData("items", "id", "integer", 1);
            migrationBuilder.InsertData("items", new[] { "id", "name" }, new[] { "integer", "text" }, new object[] { 1, "a" });
            migrationBuilder.UpdateData("items", new[] { "id" }, new[] { "integer" }, new object[] { 1 }, new[] { "name" }, new[] { "text" }, new object[] { "b" });
            migrationBuilder.DeleteData("items", "id", "integer", 1);
            migrationBuilder.Sql("INSERT INTO items (id) VALUES (1);");
            """);

        diagnostics.Should().BeEmpty();
    }

    [Fact]
    public async Task Ignores_AMethodOfTheSameNameOnAnotherType() {
        var diagnostics = await AnalyzeAsync(
            """
            new Seeder().InsertData("items", "id", 1);
            }
            }

            public sealed class Seeder {
                public void InsertData(string table, string column, object value) {
            """);

        diagnostics.Should().BeEmpty();
    }

    private static async Task<ImmutableArray<Diagnostic>> AnalyzeAsync(string statements) {
        var source = Preamble + statements + "\n    }\n}\n";
        var syntaxTree = CSharpSyntaxTree.ParseText(source, new CSharpParseOptions(LanguageVersion.Preview));
        var compilation = CSharpCompilation.Create(
            "MigrationModelReadAnalyzerTests",
            [syntaxTree],
            CreateMetadataReferences(),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        compilation.GetDiagnostics(TestContext.Current.CancellationToken)
            .Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)
            .Should().BeEmpty();

        var withAnalyzers = compilation.WithAnalyzers(
            ImmutableArray.Create<DiagnosticAnalyzer>(new MigrationModelReadAnalyzer()));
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
