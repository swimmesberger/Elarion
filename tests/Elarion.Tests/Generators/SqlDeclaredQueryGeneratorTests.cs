using AwesomeAssertions;
using Elarion.Migrations;
using Elarion.Sql.Generators;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Text;
using Xunit;

namespace Elarion.Tests.Generators;

/// <summary>
/// Declared queries in the generator (spec 0043): the body written for a <c>[SqlQuery]</c> method, its text in both
/// forms, ELSQL069 to ELSQL071, and the declared query as a fixed-text statement for the descriptions and their checks.
/// </summary>
public sealed partial class SqlDeclaredQueryGeneratorTests {
    private const string ScriptText = "CREATE TABLE devices (device_id text PRIMARY KEY);\n";

    private static readonly SchemaTable Devices = new() {
        Schema = "public",
        Name = "devices",
        Columns = [
            new SchemaColumn { Name = "device_id", Type = "text" },
            new SchemaColumn { Name = "name", Type = "text" },
            new SchemaColumn { Name = "notes", Type = "text", Nullable = true }
        ],
        PrimaryKey = ["device_id"]
    };

    private const string Records =
        """
        #nullable enable
        using System;
        using System.Collections.Generic;
        using System.Threading;
        using System.Threading.Tasks;
        using Elarion.Sql;

        namespace Sample.Domain;

        public enum DeviceKind { Sensor, Gateway }

        [SqlRecord("devices")]
        public sealed partial record Device {
            [SqlKey] public required string DeviceId { get; init; }
            public required string Name { get; init; }
            public string? Notes { get; init; }
        }

        """;

    [Fact]
    public void ADeclaredQuery_CompilesWithBothTexts_NumberingEachNameOnceByFirstAppearance() {
        var (errors, generated) = Compile(Handler(
            """
            [SqlQuery("SELECT device_id, name, notes FROM devices WHERE name = @name OR device_id = @id OR notes = @name")]
            private static partial Task<List<Device>> ByNameAsync(ISqlStatementSession db, string id, string name, CancellationToken ct);
            """), Snapshot());

        errors.Should().BeEmpty();
        generated.Should().Contain(
                "const string __named = \"SELECT device_id, name, notes FROM devices WHERE name = @name OR device_id = @id OR notes = @name\";")
            .And.Contain(
                "const string __positional = \"SELECT device_id, name, notes FROM devices WHERE name = $1 OR device_id = $2 OR notes = $1\";")
            .And.Contain("private static async partial global::System.Threading.Tasks.Task<global::System.Collections.Generic.List<global::Sample.Domain.Device>> ByNameAsync(")
            .And.Contain("ReadAllAsync<global::Sample.Domain.Device>(__command, ct)");
        // One parameter per name, in the order the positional text numbers them.
        generated.IndexOf("\"@name\"", StringComparison.Ordinal).Should()
            .BeLessThan(generated.IndexOf("\"@id\"", StringComparison.Ordinal));
        generated.Split("CreateParameter()").Should().HaveCount(3);
    }

    [Fact]
    public void ADeclaredQuery_BindsEachValueAsAColumnOfItsTypeBinds_WithTheTypeOfANull() {
        var (errors, generated) = Compile(Handler(
            """
            [SqlQuery("UPDATE devices SET notes = @notes WHERE device_id = @id AND name <> @kind::text AND @at < now() AND @guid IS NOT NULL")]
            internal static partial ValueTask<int> SetNotesAsync(ISqlStatementSession db, string id, string? notes, DeviceKind kind, DateTimeOffset at, Guid? guid);
            """), Snapshot());

        errors.Should().BeEmpty();
        generated.Should().Contain("internal static async partial global::System.Threading.Tasks.ValueTask<int> SetNotesAsync(")
            .And.Contain("if (notes is null) __parameter.DbType = global::System.Data.DbType.String;")
            .And.Contain("if (guid is null) __parameter.DbType = global::System.Data.DbType.Guid;")
            .And.Contain("__parameter.Value = at.ToUniversalTime();")
            .And.Contain("ExecuteAsync(__command, default)");
    }

    [Fact]
    public void ADeclaredQueryOfOneRow_ReadsItOrNull() {
        var (errors, generated) = Compile(Handler(
            """
            [SqlQuery("SELECT device_id, name, notes FROM devices WHERE device_id = @id")]
            public static partial Task<Device?> FindAsync(ISqlStatementSession db, string id);
            """), Snapshot());

        errors.Should().BeEmpty();
        generated.Should().Contain("ReadSingleOrDefaultAsync<global::Sample.Domain.Device>(__command, default)");
    }

    [Theory]
    [InlineData("SELECT device_id, name, notes FROM devices WHERE device_id = @id OR name = @name", "'@name' names no parameter")]
    [InlineData("SELECT device_id, name, notes FROM devices", "parameter 'id'")]
    public void APlaceholderWithoutAParameter_OrAParameterNoPlaceholderNames_IsELSQL069(string sql, string expected) {
        var result = Generate(Handler(
            $$"""
              [SqlQuery("{{sql}}")]
              private static partial Task<List<Device>> QueryAsync(ISqlStatementSession db, string id);
              """), Snapshot());

        var diagnostic = result.Diagnostics.Should().ContainSingle().Which;
        diagnostic.Id.Should().Be("ELSQL069");
        diagnostic.Severity.Should().Be(DiagnosticSeverity.Error);
        diagnostic.GetMessage().Should().Contain(expected);
    }

    [Theory]
    [InlineData("private partial Task<List<Device>> QueryAsync(ISqlStatementSession db, string id);", "'static partial'")]
    [InlineData("private static partial Task<List<Device>> QueryAsync(string id, ISqlStatementSession db);", "first parameter")]
    [InlineData("private static partial Task<List<string>> QueryAsync(ISqlStatementSession db, string id);", "[SqlRecord]")]
    [InlineData("private static partial Task<long> QueryAsync(ISqlStatementSession db, string id);", "[SqlRecord]")]
    [InlineData("private static partial List<Device> QueryAsync(ISqlStatementSession db, string id);", "[SqlRecord]")]
    [InlineData("private static partial Task<List<Device>> QueryAsync(ISqlStatementSession db, List<int> id);", "'id'")]
    [InlineData("private static partial Task<List<Device>> QueryAsync(ISqlStatementSession db, ref string id);", "by reference")]
    public void AMethodTheGeneratorCannotWrite_IsELSQL070(string method, string expected) {
        var result = Generate(Handler(
            $$"""
              [SqlQuery("SELECT device_id, name, notes FROM devices WHERE device_id = @id")]
              {{method}}
              """), Snapshot());

        result.Diagnostics.Should().Contain(d => d.Id == "ELSQL070" && d.GetMessage().Contains(expected));
        result.Diagnostics.Should().OnlyContain(d => d.Id == "ELSQL070" || d.Id.StartsWith("CS", StringComparison.Ordinal));
    }

    [Fact]
    public void AMethodOfATypeThatIsNotPartial_IsELSQL070() {
        var result = Generate(Records + """
            public sealed class Plain {
                [SqlQuery("SELECT device_id, name, notes FROM devices")]
                private static partial Task<List<Device>> AllAsync(ISqlStatementSession db);
            }
            """, Snapshot());

        result.Diagnostics.Should().Contain(d => d.Id == "ELSQL070" && d.GetMessage().Contains("'Plain', which must be 'partial'"));
    }

    [Theory]
    [InlineData("SELECT device_id, name, notes FROM devices WHERE device_id = $1", "numbers its own placeholders")]
    [InlineData("SELECT device_id, name, notes FROM devices WHERE device_id = @id; DELETE FROM devices", "more than one statement")]
    public void APositionalPlaceholder_OrASecondStatement_IsELSQL071(string sql, string expected) {
        var result = Generate(Handler(
            $$"""
              [SqlQuery("{{sql}}")]
              private static partial Task<List<Device>> QueryAsync(ISqlStatementSession db, string id);
              """), Snapshot());

        var diagnostic = result.Diagnostics.Should().ContainSingle().Which;
        diagnostic.Id.Should().Be("ELSQL071");
        diagnostic.GetMessage().Should().Contain(expected);
    }

    [Theory]
    [InlineData("Task<int>", "SELECT coalesce(count(*), 0)::integer FROM devices WHERE name = @id", "SELECT")]
    [InlineData("ValueTask<int>", "select count(*) from devices where name = @id", "SELECT")]
    [InlineData("Task<int>", "-- UPDATE devices\n/* DELETE */ ((SELECT count(*) FROM devices WHERE name = @id))", "SELECT")]
    [InlineData("Task<int>", "WITH gone AS (DELETE FROM devices WHERE name = @id RETURNING device_id) SELECT count(*) FROM gone", "SELECT")]
    [InlineData("Task<int>", "WITH RECURSIVE \"update\" AS MATERIALIZED (SELECT @id AS n) SELECT count(*) FROM \"update\"", "SELECT")]
    [InlineData("Task<int>", "(WITH a AS (SELECT @id AS n) SELECT count(*) FROM a)", "SELECT")]
    [InlineData("Task<int>", "VALUES (length(@id))", "VALUES")]
    [InlineData("Task<int>", "TABLE devices ORDER BY @id", "TABLE")]
    public void ADeclaredQueryOfRowsChanged_WhoseSqlReadsRows_IsELSQL074(string answer, string sql, string verb) {
        var source = Handler(
            $$"""
              [SqlQuery("{{sql.Replace("\n", "\\n", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal)}}")]
              private static partial {{answer}} CountAsync(ISqlStatementSession db, string id);
              """);
        var result = Generate(source, Snapshot());

        // A statement that reads rows changes none: the provider would answer -1, never the value the SQL selects.
        var diagnostic = result.Diagnostics.Should().ContainSingle(d => d.Id == "ELSQL074").Which;
        diagnostic.Severity.Should().Be(DiagnosticSeverity.Error);
        diagnostic.GetMessage().Should().Contain("'ListDevices.CountAsync'").And.Contain($"is a {verb} that reads rows")
            .And.Contain("ExecuteScalarAsync<T>");
        source[diagnostic.Location.SourceSpan.Start..].Should().StartWith("SqlQuery(");
        result.GeneratedTrees.Should().NotContain(tree => tree.FilePath.EndsWith(".SqlQuery.g.cs", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("UPDATE devices SET notes = 'SELECT' WHERE device_id = @id")]
    [InlineData("DELETE FROM devices WHERE device_id = @id RETURNING device_id")]
    [InlineData("UPDATE devices SET name = @id RETURNING device_id, name")]
    [InlineData("INSERT INTO devices (device_id, name) VALUES (@id, 'x') RETURNING device_id")]
    [InlineData("MERGE INTO devices d USING (SELECT @id AS device_id) s ON d.device_id = s.device_id WHEN NOT MATCHED THEN INSERT (device_id, name) VALUES (s.device_id, 'x')")]
    [InlineData("WITH src AS (SELECT @id AS device_id, 'x' AS name) REPLACE INTO devices (device_id, name) SELECT device_id, name FROM src")]
    [InlineData("INSERT INTO devices (device_id, name) SELECT @id, name FROM devices LIMIT 1")]
    [InlineData("-- SELECT\nWITH old AS (SELECT device_id FROM devices WHERE name = @id) DELETE FROM devices WHERE device_id IN (SELECT device_id FROM old)")]
    [InlineData("UPDATE devices SET name = $$SELECT$$ || @id")]
    public void ADeclaredQueryOfRowsChanged_WhoseStatementChangesRows_IsNotELSQL074(string sql) {
        var result = Generate(Handler(
            $$"""
              [SqlQuery("{{sql.Replace("\n", "\\n", StringComparison.Ordinal)}}")]
              private static partial Task<int> ChangeAsync(ISqlStatementSession db, string id);
              """), Snapshot());

        result.Diagnostics.Should().NotContain(d => d.Severity == DiagnosticSeverity.Error);
        result.GeneratedTrees.Should().Contain(tree => tree.FilePath.EndsWith(".SqlQuery.g.cs", StringComparison.Ordinal));
    }

    [Fact]
    public void AnAtSignInAString_AQuotedName_AComment_OrADollarQuote_IsNoPlaceholder() {
        var (errors, generated) = Compile(Handler(
            """"
            [SqlQuery("""
                SELECT device_id, name, notes FROM devices -- @a and $1
                WHERE name = 'x@b' AND notes <> E'\'@c' AND "device_id" = @id /* @d /* @e */ $2; */
                  AND name <> $$@f$$ AND name <> $tag$@g$tag$ AND jsonb_build_object('k', 1) ? 'k';
                """)]
            private static partial Task<List<Device>> QueryAsync(ISqlStatementSession db, string id);
            """"), Snapshot());

        errors.Should().BeEmpty();
        generated.Should().Contain("\\\"device_id\\\" = $1 /* @d /* @e */ $2; */");
    }

    [Fact]
    public void ADeclaredQuery_IsRegistered_InTheFormOfAnInterpolatedStatement() {
        var catalog = Catalog(Generate(Handler(
            """
            [SqlQuery("SELECT device_id, name, notes FROM devices WHERE device_id = @id OR name = @name OR notes = @id")]
            private static partial Task<List<Device>> ByIdAsync(ISqlStatementSession db, string id, string name);
            """), Snapshot()));

        // The describer derives the parameters of @pN texts; an interpolated statement of the same SQL shares the text.
        catalog.Should().Contain("SELECT device_id, name, notes FROM devices WHERE device_id = @p0 OR name = @p1 OR notes = @p0");
    }

    [Fact]
    public void ADeclaredQuery_IsCheckedAgainstItsDescription_WithTheRecordItAnswers() {
        const string text = "SELECT device_id, notes FROM devices WHERE device_id = @p0";
        var described = new SchemaStatement {
            Text = text,
            Parameters = ["text"],
            Columns = [Column("device_id", "text", false), Column("notes", "text", true)]
        };

        var result = Generate(Handler(
            """
            [SqlQuery("SELECT device_id, notes FROM devices WHERE device_id = @id")]
            private static partial Task<List<Device>> ByIdAsync(ISqlStatementSession db, string id);
            """), Snapshot([described]));

        result.Diagnostics.Select(d => d.Id).Should().Equal("ELSQL038");
    }

    [Fact]
    public void ADeclaredQueryOfRowsChanged_IsCheckedForRefusal_ButNotAgainstARecord() {
        const string text = "DELETE FROM devices WHERE device_id = @p0";
        var described = new SchemaStatement { Text = text, Parameters = ["text"], Columns = [] };

        var result = Generate(Handler(
            """
            [SqlQuery("DELETE FROM devices WHERE device_id = @id")]
            private static partial Task<int> DeleteAsync(ISqlStatementSession db, string id);
            """), Snapshot([described]));

        result.Diagnostics.Should().BeEmpty();
    }

    [Fact]
    public void ADeclaredQueryTheSnapshotDoesNotDescribe_IsAWarning() {
        var described = new SchemaStatement { Text = "SELECT 1", Columns = [Column("x", "int4", false)] };
        var result = Generate(Handler(
            """
            [SqlQuery("SELECT device_id, name, notes FROM devices WHERE device_id = @id")]
            private static partial Task<List<Device>> ByIdAsync(ISqlStatementSession db, string id);
            """), Snapshot([described]));

        result.Diagnostics.Should().ContainSingle().Which.Severity.Should().Be(DiagnosticSeverity.Warning);
    }

    [Fact]
    public void TheDeclaredQueryPipeline_IsReusedAfterAnIrrelevantEdit() {
        GeneratorCacheAssert.ReusesOutputsAfterIrrelevantEdit(
            new SqlRecordMapperGenerator(),
            Handler(
                """
                [SqlQuery("SELECT device_id, name, notes FROM devices WHERE device_id = @id")]
                private static partial Task<List<Device>> ByIdAsync(ISqlStatementSession db, string id);
                """),
            "SqlDeclaredQueries", "SqlDeclaredQueriesChecked");
    }

    private static SchemaStatementColumn Column(string name, string type, bool nullable) {
        return new SchemaStatementColumn { Name = name, Type = type, Nullable = nullable, Table = "public.devices", Column = name };
    }

    private static string Handler(string members) {
        return Records + "public sealed partial class ListDevices {\n" + members + "\n}\n";
    }

    private static SchemaSnapshot Snapshot(IReadOnlyList<SchemaStatement>? statements = null) {
        return new SchemaSnapshot {
            Provider = "postgresql",
            DefaultSchema = "public",
            Streams = [
                new SchemaSnapshotStream {
                    HistoryTable = "elarion_schema_history",
                    Steps = [new SchemaSnapshotStep("sql", "1", "V1__create_devices.sql", Checksum(ScriptText))]
                }
            ],
            Tables = [Devices],
            Statements = statements
        };
    }

    private static IReadOnlyList<string> Catalog(GeneratorDriverRunResult result) {
        result.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).Should().BeEmpty();
        var catalog = result.GeneratedTrees
            .Single(tree => tree.FilePath.EndsWith("ElarionSqlStatements.g.cs", StringComparison.Ordinal))
            .GetRoot();
        return [
            .. catalog.DescendantNodes().OfType<Microsoft.CodeAnalysis.CSharp.Syntax.LiteralExpressionSyntax>()
                .Where(literal => literal.IsKind(SyntaxKind.StringLiteralExpression))
                .Select(literal => literal.Token.ValueText)
        ];
    }

    private static GeneratorDriverRunResult Generate(string source, SchemaSnapshot? snapshot) {
        return Driver(snapshot).RunGenerators(CreateCompilation(source)).GetRunResult();
    }

    private static (IReadOnlyList<Diagnostic> Errors, string Generated) Compile(string source, SchemaSnapshot? snapshot) {
        var driver = Driver(snapshot).RunGeneratorsAndUpdateCompilation(CreateCompilation(source), out var output, out var generatorDiagnostics);
        generatorDiagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).Should().BeEmpty();
        var generated = string.Join("\n", driver.GetRunResult().GeneratedTrees
            .Where(tree => tree.FilePath.EndsWith(".SqlQuery.g.cs", StringComparison.Ordinal))
            .Select(tree => tree.GetText().ToString()));
        // A consuming project may treat warnings as errors: the generated code raises none.
        var generatedPaths = driver.GetRunResult().GeneratedTrees.Select(tree => tree.FilePath).ToHashSet();
        return ([
            .. output.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error
                                                  || (d.Severity == DiagnosticSeverity.Warning
                                                      && generatedPaths.Contains(d.Location.SourceTree?.FilePath ?? "")))
        ], generated.Replace("\r\n", "\n"));
    }

    private static GeneratorDriver Driver(SchemaSnapshot? snapshot) {
        var files = new List<AdditionalText>();
        if (snapshot is not null) files.Add(new InMemoryText("/app/" + SchemaSnapshot.FileName, snapshot.ToJson()));
        files.Add(new InMemoryText("/app/Migrations/V1__create_devices.sql", ScriptText));

        return CSharpGeneratorDriver.Create([new SqlRecordMapperGenerator().AsSourceGenerator()], files, ParseOptions);
    }

    private static CSharpCompilation CreateCompilation(string source) {
        return CSharpCompilation.Create(
            "SqlDeclaredQueryGeneratorTests",
            [CSharpSyntaxTree.ParseText(source, ParseOptions)],
            CreateMetadataReferences(),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));
    }

    private static readonly CSharpParseOptions ParseOptions = new(LanguageVersion.Preview);

    private static IReadOnlyList<MetadataReference> CreateMetadataReferences() {
        var trustedPlatformAssemblies = (string?)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES");
        trustedPlatformAssemblies.Should().NotBeNull();

        return [
            .. trustedPlatformAssemblies!
                .Split(Path.PathSeparator)
                .Select(path => SharedMetadataReferences.FromFile(path)),
            SharedMetadataReferences.FromFile(typeof(Sql.SqlRecordAttribute).Assembly.Location),
            SharedMetadataReferences.FromFile(typeof(Elarion.Abstractions.AppError).Assembly.Location)
        ];
    }

    private static string Checksum(string text) {
        return Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(text)));
    }

    private sealed class InMemoryText(string path, string text) : AdditionalText {
        public override string Path => path;

        public override SourceText GetText(CancellationToken cancellationToken = default) {
            return SourceText.From(text);
        }
    }
}
