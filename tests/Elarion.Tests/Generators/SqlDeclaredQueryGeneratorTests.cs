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
/// What a declared query answers (spec 0047) is in <c>SqlDeclaredQueryGeneratorTests.Answers.cs</c>.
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
            private static partial SqlQuery<List<Device>> ByName(string id, string name);
            """), Snapshot());

        errors.Should().BeEmpty();
        generated.Should().Contain(
                "\"SELECT device_id, name, notes FROM devices WHERE name = @name OR device_id = @id OR notes = @name\",")
            .And.Contain(
                "\"SELECT device_id, name, notes FROM devices WHERE name = $1 OR device_id = $2 OR notes = $1\",")
            .And.Contain("private static partial global::Elarion.Sql.SqlQuery<global::System.Collections.Generic.List<global::Sample.Domain.Device>> ByName(string id, string name) {")
            .And.MatchRegex(@"\(__ByName_String_String_[0-9a-f]{16}\.Definition, \[id, name\]\);")
            .And.Contain("ReadAllAsync<global::Sample.Domain.Device>(__reader, __cancellation)")
            // One parameter per name, in the order the positional text numbers them.
            .And.Contain("[1, 0]),");
    }

    [Fact]
    public void ADeclaredQuery_BindsEachValueAsAColumnOfItsTypeBinds_WithTheTypeOfANull() {
        var (errors, generated) = Compile(Handler(
            """
            [SqlQuery("UPDATE devices SET notes = @notes WHERE device_id = @id AND name <> @kind::text AND @at < now() AND @guid IS NOT NULL")]
            internal static partial SqlQuery<int> SetNotes(
                string id, string? notes, DeviceKind kind, DateTimeOffset at, Guid? guid);
            """), Snapshot());

        errors.Should().BeEmpty();
        generated.Should().Contain("internal static partial global::Elarion.Sql.SqlQuery<int> SetNotes(")
            .And.Contain("SqlQueryParameter(\"id\"),")
            .And.Contain("SqlQueryParameter(\"notes\", static (__parameter, __value) => { if (__value is null or global::System.DBNull) __parameter.DbType = global::System.Data.DbType.String; }),")
            .And.Contain("SqlQueryParameter(\"guid\", static (__parameter, __value) => { if (__value is null or global::System.DBNull) __parameter.DbType = global::System.Data.DbType.Guid; }),")
            .And.Contain("at.ToUniversalTime()")
            // The rows changed are read from no reader.
            .And.NotContain("__reader");
    }

    [Fact]
    public void ADeclaredQueryOfOneRow_ReadsItOrNull() {
        var (errors, generated) = Compile(Handler(
            """
            [SqlQuery("SELECT device_id, name, notes FROM devices WHERE device_id = @id")]
            public static partial SqlQuery<Device?> Find(string id);
            """), Snapshot());

        errors.Should().BeEmpty();
        generated.Should().Contain("ReadSingleOrDefaultAsync<global::Sample.Domain.Device>(__reader, __cancellation)");
    }

    [Theory]
    [InlineData("SELECT device_id, name, notes FROM devices WHERE device_id = @id OR name = @name", "'@name' names no parameter")]
    [InlineData("SELECT device_id, name, notes FROM devices", "parameter 'id'")]
    public void APlaceholderWithoutAParameter_OrAParameterNoPlaceholderNames_IsELSQL069(string sql, string expected) {
        var result = Generate(Handler(
            $$"""
              [SqlQuery("{{sql}}")]
              private static partial SqlQuery<List<Device>> Query(string id);
              """), Snapshot());

        var diagnostic = result.Diagnostics.Should().ContainSingle().Which;
        diagnostic.Id.Should().Be("ELSQL069");
        diagnostic.Severity.Should().Be(DiagnosticSeverity.Error);
        diagnostic.GetMessage().Should().Contain(expected);
    }

    [Theory]
    [InlineData("private partial SqlQuery<List<Device>> Query(string id);", "'static partial'")]
    [InlineData("private static partial List<Device> Query(string id);", "must answer SqlQuery")]
    [InlineData("private static partial Task<List<Device>> Query(string id);", "must answer SqlQuery")]
    [InlineData("private static partial SqlBatchResult<List<Device>> Query(string id);", "must answer SqlQuery")]
    // How a query runs is the caller's to say, and the message says how.
    [InlineData("private static partial SqlQuery<List<Device>> Query(ISqlStatementSession db, string id);", "db.RunAsync(")]
    [InlineData("private static partial SqlQuery<List<Device>> Query(string id, ISqlSession db);", "db.RunAsync(")]
    [InlineData("private static partial SqlQuery<List<Device>> Query(SqlBatch batch, string id);", "batch.Add(")]
    [InlineData("private static partial SqlQuery<List<Device>> Query(string id, CancellationToken ct);", "pass the token to RunAsync")]
    [InlineData("private static partial SqlQuery<List<Device?>> Query(string id);", "a row is never null")]
    [InlineData("private static partial SqlQuery<List<Device>> Query(IEnumerable<int> id);", "'id'")]
    [InlineData("private static partial SqlQuery<List<Device>> Query(ref string id);", "by reference")]
    public void AMethodTheGeneratorCannotWrite_IsELSQL070(string method, string expected) {
        var result = Generate(Handler(
            $$"""
              [SqlQuery("SELECT device_id, name, notes FROM devices WHERE device_id = @id")]
              {{method}}
              """), Snapshot());

        result.Diagnostics.Should().Contain(d => d.Id == "ELSQL070" && d.GetMessage().Contains(expected));
        result.Diagnostics.Should().OnlyContain(d => d.Id == "ELSQL070" || d.Id.StartsWith("CS", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("SqlQuery<int>", "DELETE FROM devices")]
    [InlineData("SqlQuery", "DELETE FROM devices")]
    [InlineData("SqlQuery<List<Device>>", "SELECT device_id, name, notes FROM devices")]
    public void AMethodWithoutParameters_Compiles(string answer, string sql) {
        var (errors, generated) = Compile(Handler(
            $$"""
              [SqlQuery("{{sql}}")]
              private static partial {{answer}} All();
              """), Snapshot());

        errors.Should().BeEmpty();
        generated.Should().MatchRegex(@"\(__All_[0-9a-f]{16}\.Definition, \[\]\);");
    }

    [Fact]
    public void MethodsWhoseNamesAndTypesRunTogether_AreSeparateQueries() {
        var (errors, generated) = Compile(Records + """
            public static partial class Device_ {
                [SqlQuery("DELETE FROM devices WHERE name = @id")]
                public static partial SqlQuery<int> Drop(string id);

                [SqlQuery("DELETE FROM devices")]
                public static partial SqlQuery<int> Drop_String();

                [SqlQuery("DELETE FROM devices")]
                public static partial SqlQuery<int> LogDrop();

                public static partial class Log {
                    [SqlQuery("DELETE FROM devices")]
                    public static partial SqlQuery<int> Drop();
                }
            }

            public static partial class Device_Log {
                [SqlQuery("DELETE FROM devices")]
                public static partial SqlQuery<int> Drop();
            }
            """, Snapshot());

        errors.Should().BeEmpty();
        generated.Split("SqlQueryDefinition<int> Definition").Should().HaveCount(6);
    }

    // The types read alike without their dots, and the names of generated files are compared without case.
    [Fact]
    public void OverloadsAndNamesThatReadAlike_AreSeparateQueries() {
        var (errors, generated) = Compile(Records + """
            public static class Unit {
                public readonly record struct Kind(string Value) : ISqlConverter<Kind, string> {
                    public static string ToProvider(Kind value) => value.Value;
                    public static Kind FromProvider(string value) => new(value);
                }
            }

            public readonly record struct UnitKind(string Value) : ISqlConverter<UnitKind, string> {
                public static string ToProvider(UnitKind value) => value.Value;
                public static UnitKind FromProvider(string value) => new(value);
            }

            public static partial class DeviceQueries {
                [SqlQuery("DELETE FROM devices WHERE name = @kind")]
                public static partial SqlQuery<int> Drop(Unit.Kind kind);

                [SqlQuery("DELETE FROM devices WHERE name = @kind")]
                public static partial SqlQuery<int> Drop(UnitKind kind);

                [SqlQuery("DELETE FROM devices")]
                public static partial SqlQuery<int> Clear();

                [SqlQuery("DELETE FROM devices")]
                public static partial SqlQuery<int> CLEAR();
            }
            """, Snapshot());

        errors.Should().BeEmpty();
        generated.Split("SqlQueryDefinition<int> Definition").Should().HaveCount(5);
    }

    [Fact]
    public void AnExtensionMethod_ExtendsItsFirstValue() {
        var (errors, generated) = Compile(Records + """
            public static partial class DeviceQueries {
                [SqlQuery("SELECT device_id, name, notes FROM devices WHERE device_id = @id")]
                public static partial SqlQuery<Device?> AsDevice(this string id);
            }
            """, Snapshot());

        errors.Should().BeEmpty();
        generated.Should().Contain("AsDevice(this string id)");
    }

    [Fact]
    public void AMethodOfATypeThatIsNotPartial_IsELSQL070() {
        var result = Generate(Records + """
            public sealed class Plain {
                [SqlQuery("SELECT device_id, name, notes FROM devices")]
                private static partial SqlQuery<List<Device>> All();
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
              private static partial SqlQuery<List<Device>> Query(string id);
              """), Snapshot());

        var diagnostic = result.Diagnostics.Should().ContainSingle().Which;
        diagnostic.Id.Should().Be("ELSQL071");
        diagnostic.GetMessage().Should().Contain(expected);
    }

    [Theory]
    [InlineData("UPDATE devices SET notes = 'SELECT' WHERE device_id = @id")]
    [InlineData("MERGE INTO devices d USING (SELECT @id AS device_id) s ON d.device_id = s.device_id WHEN NOT MATCHED THEN INSERT (device_id, name) VALUES (s.device_id, 'x')")]
    [InlineData("WITH src AS (SELECT @id AS device_id, 'x' AS name) REPLACE INTO devices (device_id, name) SELECT device_id, name FROM src")]
    [InlineData("INSERT INTO devices (device_id, name) SELECT @id, name FROM devices LIMIT 1")]
    [InlineData("-- SELECT\nWITH old AS (SELECT device_id FROM devices WHERE name = @id) DELETE FROM devices WHERE device_id IN (SELECT device_id FROM old)")]
    [InlineData("UPDATE devices SET name = $$SELECT$$ || @id")]
    [InlineData("WITH gone AS (DELETE FROM devices WHERE name = @id RETURNING device_id) DELETE FROM devices WHERE device_id IN (SELECT device_id FROM gone)")]
    [InlineData("UPDATE devices SET name = (SELECT name FROM devices WHERE device_id = @id) WHERE notes = 'returning'")]
    public void ADeclaredQueryOfRowsChanged_WhoseStatementChangesRows_AnswersTheRowsChanged(string sql) {
        var (errors, generated) = Compile(Handler(
            $$"""
              [SqlQuery("{{sql.Replace("\n", "\\n", StringComparison.Ordinal)}}")]
              private static partial SqlQuery<int> Change(string id);
              """), Snapshot());

        errors.Should().BeEmpty();
        generated.Should().Contain("SqlQueryDefinition<int>").And.NotContain("__reader");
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
            private static partial SqlQuery<List<Device>> Query(string id);
            """"), Snapshot());

        errors.Should().BeEmpty();
        generated.Should().Contain("\\\"device_id\\\" = $1 /* @d /* @e */ $2; */");
    }

    [Fact]
    public void ADeclaredQuery_IsRegistered_InTheFormOfAnInterpolatedStatement() {
        var catalog = Catalog(Generate(Handler(
            """
            [SqlQuery("SELECT device_id, name, notes FROM devices WHERE device_id = @id OR name = @name OR notes = @id")]
            private static partial SqlQuery<List<Device>> ById(string id, string name);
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
            private static partial SqlQuery<List<Device>> ById(string id);
            """), Snapshot([described]));

        result.Diagnostics.Select(d => d.Id).Should().Equal("ELSQL038");
    }

    [Fact]
    public void ADeclaredQueryTheDatabaseRefuses_IsELSQL037() {
        var refused = new SchemaStatement {
            Text = "SELECT device_id, name, notes FROM devices WHERE colour = @p0",
            Error = new SchemaStatementError("42703", "column \"colour\" does not exist")
        };

        var result = Generate(Handler(
            """
            [SqlQuery("SELECT device_id, name, notes FROM devices WHERE colour = @colour")]
            private static partial SqlQuery<List<Device>> OfColour(string colour);
            """), Snapshot([refused]));

        var diagnostic = result.Diagnostics.Should().ContainSingle().Which;
        diagnostic.Id.Should().Be("ELSQL037");
        diagnostic.Severity.Should().Be(DiagnosticSeverity.Error);
    }

    [Fact]
    public void ADeclaredQueryOfRowsChanged_IsCheckedForRefusal_ButNotAgainstARecord() {
        const string text = "DELETE FROM devices WHERE device_id = @p0";
        var described = new SchemaStatement { Text = text, Parameters = ["text"], Columns = [] };

        var result = Generate(Handler(
            """
            [SqlQuery("DELETE FROM devices WHERE device_id = @id")]
            private static partial SqlQuery<int> Delete(string id);
            """), Snapshot([described]));

        result.Diagnostics.Should().BeEmpty();
    }

    [Fact]
    public void ADeclaredQueryTheSnapshotDoesNotDescribe_IsAWarning() {
        var described = new SchemaStatement { Text = "SELECT 1", Columns = [Column("x", "int4", false)] };
        var result = Generate(Handler(
            """
            [SqlQuery("SELECT device_id, name, notes FROM devices WHERE device_id = @id")]
            private static partial SqlQuery<List<Device>> ById(string id);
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
                private static partial SqlQuery<List<Device>> ById(string id);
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
