using AwesomeAssertions;
using Elarion.Migrations;
using Elarion.Sql.Generators;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Text;
using Xunit;

namespace Elarion.Tests.Generators;

/// <summary>
/// Row records from a statement (spec 0040, FR-014, FR-015, FR-017): <c>[SqlRecord(FromStatement = …)]</c> registers
/// its statement for <c>db snapshot</c>, gets a property per result column from the statement's description, keeps and
/// checks the properties it declares, waits for a description with <c>ELSQL064</c>, and is refused with <c>ELSQL063</c>.
/// The snapshots are written by <see cref="SchemaSnapshot"/> itself, so the generator reads the file <c>db snapshot</c>
/// writes.
/// </summary>
public sealed class SqlRowStatementGeneratorTests {
    private const string ScriptText = "CREATE TABLE devices (device_id text PRIMARY KEY);\n";

    private const string QueryText =
        "SELECT d.device_id, d.name, o.name AS owner_name, count(*) AS readings, d.installed_at FROM devices d "
        + "LEFT JOIN owners o ON o.id = d.owner WHERE d.device_id = @p0 GROUP BY 1, 2, 3, 5";

    private static readonly SchemaStatement QueryDescribed = new() {
        Text = QueryText,
        Parameters = ["text"],
        Columns = [
            Column("device_id", "text", false, "public.devices"),
            Column("name", "text", false, "public.devices"),
            // The nullable side of the left join: db snapshot marks it nullable (ADR-0176).
            Column("name", "text", true, "public.owners") with { Name = "owner_name" },
            new SchemaStatementColumn { Name = "readings", Type = "int8" },
            Column("installed_at", "timestamptz", true, "public.devices")
        ]
    };

    private const string Usings =
        """
        #nullable enable
        using System.Collections.Generic;
        using System.Threading;
        using System.Threading.Tasks;
        using Elarion.Sql;

        namespace Sample.Domain;

        [SqlRecord("devices")]
        public sealed partial record Device {
            [SqlKey] public required string DeviceId { get; init; }
            public required string Name { get; init; }
        }

        """;

    private const string Row =
        """"
        [SqlRecord(FromStatement = nameof(Query))]
        public sealed partial record DeviceReading {
            public static SqlStatement Query(string id) => new(
                $"""
                 SELECT d.device_id, d.name, o.name AS owner_name, count(*) AS readings, d.installed_at FROM {Device.Table} d LEFT JOIN owners o ON o.id = d.owner WHERE d.device_id = {id} GROUP BY 1, 2, 3, 5
                 """);
        }

        """";

    private const string Usage =
        """
        public static class Readings {
            public static async Task<string> Describe(ISqlSession db, string id, CancellationToken ct) {
                var rows = await db.QueryAsync<DeviceReading>(DeviceReading.Query(id), ct);
                var row = rows[0];
                long? readings = row.Readings;
                System.DateTimeOffset? installed = row.InstalledAt;
                string? owner = row.OwnerName;
                return row.DeviceId + row.Name + owner + readings + installed;
            }
        }
        """;

    [Fact]
    public void TheStatement_IsRegistered_WithItsRecordsTableAndItsParametersNumbered() {
        var result = Generate(Usings + Row, Snapshot(statements: []));

        Catalog(result).Should().Equal(QueryText);
    }

    [Fact]
    public void ADescribedStatement_WritesAPropertyPerResultColumn_ThatTheCodeReads() {
        var (errors, generated) = Compile(Usings + Row + Usage, Snapshot(statements: [QueryDescribed]));

        errors.Should().BeEmpty();
        generated.Should().Contain("public required string DeviceId { get; init; }")
            .And.Contain("public required string Name { get; init; }")
            .And.Contain("public string? OwnerName { get; init; }")
            .And.Contain("public long? Readings { get; init; }")
            .And.Contain("public global::System.DateTimeOffset? InstalledAt { get; init; }")
            .And.Contain("/// The result column 'owner_name', read from public.owners.name, of the statement 'Query'.");
    }

    [Fact]
    public void ADeclaredProperty_ReplacesTheGeneratedOne_AndIsCheckedAgainstItsColumn() {
        var declared = Row.Replace(
            "public sealed partial record DeviceReading {",
            "public sealed partial record DeviceReading {\n    public long Readings { get; init; }\n    public string Label { get; init; } = \"\";");
        var result = Generate(Usings + declared, Snapshot(statements: [QueryDescribed]));

        Ids(result).Should().Equal("ELSQL038");
        result.Diagnostics[0].GetMessage().Should().Contain("'label'");
        Generated(result, "Sample_Domain_DeviceReading.SqlSchema.g.cs").Should().NotContain("Readings");

        var nullable = Row.Replace(
            "public sealed partial record DeviceReading {",
            "public sealed partial record DeviceReading {\n    public string OwnerName { get; init; } = \"\";");
        var diagnostic = Generate(Usings + nullable, Snapshot(statements: [QueryDescribed])).Diagnostics.Should().ContainSingle().Which;
        diagnostic.Id.Should().Be("ELSQL040");
        diagnostic.GetMessage().Should().Contain("'owner_name'").And.Contain("public.owners.name");
    }

    [Fact]
    public void ATenantScopedRowRecord_IsAnError_AndRegistersNoTenantTable() {
        // Spec 0042, FR-001: a row record maps no table, so [SqlTenantScoped] on it would scope nothing.
        var scoped = Row.Replace("[SqlRecord(FromStatement = nameof(Query))]",
            "[SqlRecord(FromStatement = nameof(Query))]\n[SqlTenantScoped(Column = \"device_id\")]");

        var result = Generate(Usings + scoped, Snapshot(statements: [QueryDescribed]));

        var diagnostic = result.Diagnostics.Should().ContainSingle().Which;
        diagnostic.Id.Should().Be("ELSQL066");
        diagnostic.Severity.Should().Be(DiagnosticSeverity.Error);
        diagnostic.GetMessage().Should().Contain("a row record from a statement maps no table")
            .And.Contain("ELSQL068");
        result.GeneratedTrees.Should().NotContain(tree => tree.FilePath.EndsWith("ElarionSqlTenantTables.g.cs", StringComparison.Ordinal));
        Generated(result, "Sample_Domain_DeviceReading.SqlMapper.g.cs").Should().NotContain("Tenant");
    }

    [Theory]
    [InlineData("SELECT name FROM {Device.Table}", "", true)]
    [InlineData("SELECT name FROM {Device.Table} WHERE tenant_id = {tenant}", "", false)]
    [InlineData("SELECT name FROM {Device.Table}", "[System.Diagnostics.CodeAnalysis.SuppressMessage(\"Elarion.Sql\", \"ELSQL068\")]", false)]
    public void TheStatementOfARowRecord_OverATenantScopedTable_IsCheckedForTheTenantColumn(string text, string suppress,
        bool warns) {
        // Spec 0042, FR-010: the statement is where a row record's tenant filter goes.
        var source = Usings.Replace("[SqlRecord(\"devices\")]", "[SqlRecord(\"devices\")]\n[SqlTenantScoped]")
                         .Replace("public required string Name { get; init; }",
                             "public required string Name { get; init; }\n    public System.Guid TenantId { get; init; }")
                     + "[SqlRecord(FromStatement = nameof(Query))]\npublic sealed partial record DeviceName {\n"
                     + "    public required string Name { get; init; }\n"
                     + "    " + suppress + "\n    public static SqlStatement Query(System.Guid tenant) => new($\"" + text + "\");\n}\n";

        var result = Generate(source, Snapshot(statements: [], tenant: true));

        result.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).Should().BeEmpty();
        if (warns)
            result.Diagnostics.Should().ContainSingle(d => d.Id == "ELSQL068").Which.GetMessage()
                .Should().Contain("'devices'").And.Contain("'tenant_id'");
        else
            Ids(result).Should().NotContain("ELSQL068");
    }

    [Fact]
    public void WithoutItsDescription_TheRecordWaits_WithAWarning() {
        var keeps = Row.Replace(
            "public sealed partial record DeviceReading {",
            "public sealed partial record DeviceReading {\n    public required string DeviceId { get; init; }");

        foreach (var (snapshot, scripts, reason) in new (SchemaSnapshot?, IReadOnlyList<(string, string)>?, string)[] {
                     (null, null, "no readable schema snapshot"),
                     (Snapshot(statements: null), null, "describes no statement yet"),
                     (Snapshot(statements: []), null, "does not describe its statement"),
                     (Snapshot(statements: [QueryDescribed]), [("V1__create_devices.sql", ScriptText), ("V2__more.sql", "SELECT 1;\n")],
                         "older than the migration scripts")
                 }) {
            var result = Generate(Usings + keeps, snapshot, scripts);
            var waiting = result.Diagnostics.Should().ContainSingle(d => d.Id == "ELSQL064").Which;
            waiting.Severity.Should().Be(DiagnosticSeverity.Warning);
            waiting.GetMessage().Should().Contain(reason);
            result.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).Should().BeEmpty();
            result.GeneratedTrees.Should().Contain(tree => tree.FilePath.EndsWith("Sample_Domain_DeviceReading.SqlMapper.g.cs", StringComparison.Ordinal));
            result.GeneratedTrees.Should().NotContain(tree => tree.FilePath.EndsWith(".SqlSchema.g.cs", StringComparison.Ordinal));
        }
    }

    [Fact]
    public void AStatementTheDatabaseRefuses_IsAnError() {
        var refused = new SchemaStatement { Text = QueryText, Error = new SchemaStatementError("42P01", "relation \"owners\" does not exist") };

        var diagnostic = Generate(Usings + Row, Snapshot(statements: [refused])).Diagnostics.Should().ContainSingle().Which;

        diagnostic.Id.Should().Be("ELSQL037");
        diagnostic.GetMessage().Should().Contain("42P01");
    }

    [Theory]
    [InlineData("[SqlRecord(FromStatement = \"Missing\")]", "public static SqlStatement Query => new($\"SELECT 1 AS one\");",
        "has no member 'Missing'")]
    [InlineData("[SqlRecord(FromStatement = nameof(Query))]", "public SqlStatement Query => new($\"SELECT 1 AS one\");",
        "is not a static member that returns SqlStatement")]
    [InlineData("[SqlRecord(FromStatement = nameof(Query))]", "public static SqlStatement Query => SqlStatement.Verbatim(\"SELECT 1 AS one\");",
        "does not return new SqlStatement")]
    [InlineData("[SqlRecord(FromStatement = nameof(Query))]",
        "public static SqlStatement Query(SqlWhere where) => new($\"SELECT 1 AS one {where}\");", "is not fixed text")]
    [InlineData("[SqlRecord(\"devices\", FromStatement = nameof(Query))]", "public static SqlStatement Query => new($\"SELECT 1 AS one\");",
        "names the table 'devices'")]
    [InlineData("[SqlRecord(FromSchema = true, FromStatement = nameof(Query))]",
        "public static SqlStatement Query => new($\"SELECT 1 AS one\");", "choose one of FromSchema and FromStatement")]
    [InlineData("[SqlRecord(FromStatement = nameof(Query))]",
        "[SqlKey] public int One { get; init; }\npublic static SqlStatement Query => new($\"SELECT 1 AS one\");", "declares a key")]
    public void AnInvalidFromStatement_IsAnError(string attribute, string members, string expected) {
        var source = Usings + attribute + "\npublic sealed partial record Row {\n" + members + "\n}\n";

        var diagnostic = Generate(source, Snapshot(statements: [])).Diagnostics.Should().ContainSingle().Which;

        diagnostic.Id.Should().Be("ELSQL063");
        diagnostic.Severity.Should().Be(DiagnosticSeverity.Error);
        diagnostic.GetMessage().Should().Contain(expected);
    }

    [Theory]
    [InlineData("payload", "jsonb", "has the type 'jsonb', which it does not map")]
    [InlineData("name", "text", "collides with a member or another result column")]
    public void AResultColumnItCannotMapOrName_IsAnError(string name, string type, string expected) {
        var described = QueryDescribed with { Columns = [.. QueryDescribed.Columns, new SchemaStatementColumn { Name = name, Type = type }] };

        var diagnostic = Generate(Usings + Row, Snapshot(statements: [described])).Diagnostics.Should().ContainSingle().Which;

        diagnostic.Id.Should().Be("ELSQL063");
        diagnostic.GetMessage().Should().Contain(expected);
    }

    [Fact]
    public void TheRowPipeline_IsReusedAfterAnIrrelevantEdit() {
        GeneratorCacheAssert.ReusesOutputsAfterIrrelevantEdit(
            new SqlRecordMapperGenerator(), Usings + Row, "SqlRowStatements", "SqlRecordsChecked");
    }

    private static SchemaStatementColumn Column(string name, string type, bool nullable, string table) {
        return new SchemaStatementColumn { Name = name, Type = type, Nullable = nullable, Table = table, Column = name };
    }

    private static SchemaSnapshot Snapshot(IReadOnlyList<SchemaStatement>? statements, bool tenant = false) {
        return new SchemaSnapshot {
            Provider = "postgresql",
            DefaultSchema = "public",
            Streams = [
                new SchemaSnapshotStream {
                    HistoryTable = "elarion_schema_history",
                    Steps = [new SchemaSnapshotStep("sql", "1", "V1__create_devices.sql", Checksum(ScriptText))]
                }
            ],
            Tables = [
                new SchemaTable {
                    Schema = "public",
                    Name = "devices",
                    Columns = [
                        new SchemaColumn { Name = "device_id", Type = "text" }, new SchemaColumn { Name = "name", Type = "text" },
                        .. tenant ? [new SchemaColumn { Name = "tenant_id", Type = "uuid" }] : Array.Empty<SchemaColumn>()
                    ],
                    PrimaryKey = ["device_id"]
                }
            ],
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

    private static IReadOnlyList<string> Ids(GeneratorDriverRunResult result) {
        return [.. result.Diagnostics.Select(d => d.Id)];
    }

    private static string Generated(GeneratorDriverRunResult result, string fileName) {
        return result.GeneratedTrees
            .Single(tree => string.Equals(Path.GetFileName(tree.FilePath), fileName, StringComparison.Ordinal))
            .GetText()
            .ToString();
    }

    private static GeneratorDriverRunResult Generate(string source, SchemaSnapshot? snapshot,
        IReadOnlyList<(string Name, string Text)>? scripts = null) {
        return Driver(snapshot, scripts).RunGenerators(CreateCompilation(source)).GetRunResult();
    }

    private static (IReadOnlyList<Diagnostic> Errors, string Generated) Compile(string source, SchemaSnapshot? snapshot) {
        var driver = Driver(snapshot, null).RunGeneratorsAndUpdateCompilation(CreateCompilation(source), out var output, out var generatorDiagnostics);
        generatorDiagnostics.Should().BeEmpty();
        var generated = string.Join("\n", driver.GetRunResult().GeneratedTrees.Select(tree => tree.GetText().ToString()));
        return ([.. output.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error)], generated.Replace("\r\n", "\n"));
    }

    private static GeneratorDriver Driver(SchemaSnapshot? snapshot, IReadOnlyList<(string Name, string Text)>? scripts) {
        var files = new List<AdditionalText>();
        if (snapshot is not null) files.Add(new InMemoryText("/app/" + SchemaSnapshot.FileName, snapshot.ToJson()));
        foreach (var (name, content) in scripts ?? [("V1__create_devices.sql", ScriptText)])
            files.Add(new InMemoryText("/app/Migrations/" + name, content));

        return CSharpGeneratorDriver.Create([new SqlRecordMapperGenerator().AsSourceGenerator()], files, ParseOptions);
    }

    private static CSharpCompilation CreateCompilation(string source) {
        return CSharpCompilation.Create(
            "SqlRowStatementGeneratorTests",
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
            SharedMetadataReferences.FromFile(typeof(Elarion.Paging.SortKeySet).Assembly.Location),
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
