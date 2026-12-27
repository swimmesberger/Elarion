using AwesomeAssertions;
using Elarion.Migrations;
using Elarion.Sql.Generators;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;
using Xunit;

namespace Elarion.Tests.Generators;

/// <summary>
/// The names of tables, schemas and columns in the generated SQL (ADR-0185): a name is its real spelling, the SQL quotes
/// it unless PostgreSQL folds it to itself and it is no reserved word, a quoted name in an attribute is the same name, the
/// snapshot's spelling wins over one that differs in case alone, and a property without <c>[SqlColumn]</c> of a record
/// from the schema maps the column named like the property. A schema in lower-case snake_case keeps the text it had.
/// </summary>
public sealed class SqlNamesGeneratorTests {
    private const string Npgsql = "[assembly: Elarion.Sql.UseElarionSql(Provider = Elarion.Sql.SqlProvider.Npgsql)]";

    // A table as EF Core creates it on Npgsql: PascalCase names, quoted.
    private static readonly SchemaTable Members = new() {
        Schema = "public",
        Name = "WorkspaceMembers",
        Columns = [
            new SchemaColumn { Name = "Id", Type = "uuid" },
            new SchemaColumn { Name = "WorkspaceId", Type = "uuid" },
            new SchemaColumn { Name = "UserId", Type = "text" },
            new SchemaColumn { Name = "Role", Type = "text" },
            new SchemaColumn { Name = "JoinedAt", Type = "timestamptz" },
            new SchemaColumn { Name = "left_at", Type = "timestamptz", Nullable = true }
        ],
        PrimaryKey = ["Id"]
    };

    private static readonly SchemaSnapshot Snapshot = new() {
        Provider = "postgresql",
        DefaultSchema = "public",
        Tables = [
            Members,
            new SchemaTable {
                Schema = "public", Name = "devices",
                Columns = [new SchemaColumn { Name = "device_id", Type = "text" }, new SchemaColumn { Name = "name", Type = "text" }],
                PrimaryKey = ["device_id"]
            },
            new SchemaTable {
                Schema = "public", Name = "Codes",
                Columns = [
                    new SchemaColumn { Name = "id", Type = "int4" }, new SchemaColumn { Name = "CODE", Type = "text" },
                    new SchemaColumn { Name = "code", Type = "text" }
                ],
                PrimaryKey = ["id"]
            }
        ],
        Statements = []
    };

    private const string Member =
        """
        [SqlRecord("WorkspaceMembers")]
        public sealed partial record WorkspaceMember {
            [SqlKey, SqlColumn("Id")] public required System.Guid Id { get; init; }
            [SqlColumn("UserId")] public required string UserId { get; init; }
            [SqlColumn("Role")] public required string Role { get; init; }
        }
        """;

    [Fact]
    public void AMixedCaseTable_AndItsColumns_AreQuotedInEveryStatement() {
        var result = Generate(Record(Member), Npgsql, null);

        var mapper = Generated(result, "Sample_Domain_WorkspaceMember.SqlMapper.g.cs");
        var constants = Constants(mapper);
        constants["TableName"].Should().Be("\"WorkspaceMembers\"");
        constants["Select"].Should().Be("SELECT \"Id\", \"UserId\", \"Role\" FROM \"WorkspaceMembers\"");
        constants["Insert"].Should().Be("INSERT INTO \"WorkspaceMembers\" (\"Id\", \"UserId\", \"Role\") VALUES (@Id, @UserId, @Role)");
        constants["FindByKey"].Should().Be("SELECT \"Id\", \"UserId\", \"Role\" FROM \"WorkspaceMembers\" WHERE \"Id\" = @Id");
        constants["FindByKeys"].Should().Be("SELECT \"Id\", \"UserId\", \"Role\" FROM \"WorkspaceMembers\" WHERE \"Id\" = ANY(@Id) ORDER BY \"Id\"");
        constants["DeleteByKey"].Should().Be("DELETE FROM \"WorkspaceMembers\" WHERE \"Id\" = @Id");
        constants["DeleteByKeys"].Should().Be("DELETE FROM \"WorkspaceMembers\" WHERE \"Id\" = ANY(@Id)");
        constants["OverwriteByKey"].Should().Be("UPDATE \"WorkspaceMembers\" SET \"UserId\" = @UserId, \"Role\" = @Role WHERE \"Id\" = @Id");
        constants["Upsert"].Should().Be("INSERT INTO \"WorkspaceMembers\" (\"Id\", \"UserId\", \"Role\") VALUES (@Id, @UserId, @Role) "
                                        + "ON CONFLICT (\"Id\") DO UPDATE SET \"UserId\" = EXCLUDED.\"UserId\", \"Role\" = EXCLUDED.\"Role\"");
        constants["InsertManyRows"].Should().Be("INSERT INTO \"WorkspaceMembers\" (\"Id\", \"UserId\", \"Role\") SELECT * FROM unnest(@Id, @UserId, @Role) "
                                                    + "AS src (\"Id\", \"UserId\", \"Role\")");
        constants["UpdateManyRows"].Should().Be("UPDATE \"WorkspaceMembers\" SET \"UserId\" = elarion_v.p1, \"Role\" = elarion_v.p2 "
                                                + "FROM unnest(@Id, @UserId, @Role) AS elarion_v(p0, p1, p2) WHERE \"Id\" = elarion_v.p0");
        constants["CopyIn"].Should().Be("COPY \"WorkspaceMembers\" (\"Id\", \"UserId\", \"Role\") FROM STDIN (FORMAT BINARY)");
        constants["Columns.UserId"].Should().Be("\"UserId\"");
        constants["Columns.All"].Should().Be("\"Id\", \"UserId\", \"Role\"");
        constants["Columns.AllParameters"].Should().Be("@Id, @UserId, @Role");
        constants["Columns.AllAssignments"].Should().Be("\"Id\" = @Id, \"UserId\" = @UserId, \"Role\" = @Role");

        // The reader and the parameters use the real spelling; the column's constant is SQL text.
        mapper.Should().Contain("UserId = reader.GetOrdinal(\"UserId\");")
            .And.Contain("parameter.ParameterName = \"UserId\";");
        Generated(result, "Sample_Domain_WorkspaceMember.SqlRecord.g.cs")
            .Should().Contain("new(\"\\\"WorkspaceMembers\\\"\", \"\\\"UserId\\\"\")");
        CompileErrors(Record(Member), Npgsql, null).Should().BeEmpty();
    }

    [Fact]
    public void AQuotedNameInAnAttribute_IsTheSameName() {
        var quoted = Member.Replace("[SqlRecord(\"WorkspaceMembers\")]", "[SqlRecord(\"\\\"WorkspaceMembers\\\"\")]")
            .Replace("[SqlColumn(\"Role\")]", "[SqlColumn(\"\\\"Role\\\"\")]");
        quoted.Should().Contain("\\\"Role\\\"");

        var plain = Constants(Generated(Generate(Record(Member), Npgsql, null), "Sample_Domain_WorkspaceMember.SqlMapper.g.cs"));
        var written = Constants(Generated(Generate(Record(quoted), Npgsql, null), "Sample_Domain_WorkspaceMember.SqlMapper.g.cs"));

        written.Should().BeEquivalentTo(plain);
    }

    [Fact]
    public void ASchemaQualifiedName_QuotesEachPartThatNeedsIt() {
        var result = Generate(Record(
            """
            [SqlRecord("billing.Invoices"), SqlArchive]
            public sealed partial record Invoice {
                [SqlKey] public long Id { get; init; }
            }

            [SqlRecord("\"Billing\".\"Invoices\"")]
            public sealed partial record BillingInvoice {
                [SqlKey] public long Id { get; init; }
            }
            """), Npgsql, null);

        var invoice = Constants(Generated(result, "Sample_Domain_Invoice.SqlMapper.g.cs"));
        invoice["Select"].Should().Be("SELECT id FROM billing.\"Invoices\"");
        invoice["ArchiveTableName"].Should().Be("billing.\"Invoices_archive\"");
        Constants(Generated(result, "Sample_Domain_BillingInvoice.SqlMapper.g.cs"))["Select"]
            .Should().Be("SELECT id FROM \"Billing\".\"Invoices\"");
    }

    [Fact]
    public void AReservedWord_OrAQuoteInAName_IsQuoted_AndItsParameterIsAPlainName() {
        var result = Generate(Record(
            """
            [SqlRecord("order")]
            public sealed partial record Order {
                [SqlKey] public long Id { get; init; }
                [SqlColumn("user")] public string User { get; init; } = "";
                [SqlColumn("odd\"name")] public string Odd { get; init; } = "";
                [SqlColumn("Unit Price")] public decimal UnitPrice { get; init; }
            }
            """), Npgsql, null);

        var constants = Constants(Generated(result, "Sample_Domain_Order.SqlMapper.g.cs"));
        constants["Insert"].Should().Be(
            "INSERT INTO \"order\" (id, \"user\", \"odd\"\"name\", \"Unit Price\") VALUES (@id, @user, @odd_name, @Unit_Price)");
    }

    [Fact]
    public void ALowerCaseSnakeCaseSchema_KeepsItsText() {
        var result = Generate(Record(
            """
            [SqlRecord("devices")]
            public sealed partial record Device {
                [SqlKey] public required string DeviceId { get; init; }
                public string Name { get; init; } = "";
            }
            """), Npgsql, Snapshot);

        result.Diagnostics.Should().BeEmpty();
        var mapper = Generated(result, "Sample_Domain_Device.SqlMapper.g.cs");
        Constants(mapper)["FindByKey"].Should().Be("SELECT device_id, name FROM devices WHERE device_id = @device_id");
        mapper.Should().Contain("DeviceId = reader.GetOrdinal(Columns.DeviceId);")
            .And.Contain("parameter.ParameterName = Columns.DeviceId;");
    }

    [Fact]
    public void ANameThatDiffersFromTheSnapshotsInCaseAlone_TakesTheSnapshotsSpelling() {
        var result = Generate(Record(
            """
            [SqlRecord("Devices")]
            public sealed partial record Device {
                [SqlKey, SqlColumn("Device_Id")] public required string DeviceId { get; init; }
                [SqlColumn("NAME")] public string Name { get; init; } = "";
            }
            """), Npgsql, Snapshot);

        result.Diagnostics.Should().BeEmpty();
        Constants(Generated(result, "Sample_Domain_Device.SqlMapper.g.cs"))["FindByKey"]
            .Should().Be("SELECT device_id, name FROM devices WHERE device_id = @device_id");
    }

    [Fact]
    public void AnExactSpelling_WinsOverOneInAnotherCase_AndAPropertyThatMatchesTwoColumnsAlikeIsReported() {
        var exact = Generate(Record(
            """
            [SqlRecord("Codes")]
            public sealed partial record Code {
                [SqlKey] public int Id { get; init; }
                [SqlColumn("code")] public string Lower { get; init; } = "";
                [SqlColumn("CODE")] public string Upper { get; init; } = "";
            }
            """), Npgsql, Snapshot);
        exact.Diagnostics.Should().BeEmpty();
        Constants(Generated(exact, "Sample_Domain_Code.SqlMapper.g.cs"))["Select"].Should().Be("SELECT id, code, \"CODE\" FROM \"Codes\"");

        var ambiguous = Generate(Record(
            """
            [SqlRecord("Codes", FromSchema = true)]
            public sealed partial record CodeRow {
                public required string Code { get; init; }
            }
            """), Npgsql, Snapshot);
        var diagnostic = ambiguous.Diagnostics.Should().ContainSingle().Which;
        diagnostic.Id.Should().Be("ELSQL065");
        diagnostic.GetMessage().Should().Contain("CodeRow.Code'").And.Contain("'CODE', 'code'").And.Contain("public.Codes");
    }

    [Fact]
    public void ARecordFromTheSchema_OverAnEfCoreTable_MapsADeclaredPropertyByTheColumnsName() {
        const string records =
            """
            public enum MemberRole { Owner, Member }

            [SqlRecord("WorkspaceMembers", FromSchema = true)]
            public sealed partial record WorkspaceMember {
                public required MemberRole Role { get; init; }
                public System.DateTimeOffset? LeftAt { get; init; }
            }
            """;
        const string usage =
            """
            namespace Sample.Usage {
                using Sample.Domain;

                public static class Use {
                    public static WorkspaceMember Create() => new() {
                        Id = System.Guid.NewGuid(), WorkspaceId = System.Guid.NewGuid(), UserId = "u-1", Role = MemberRole.Owner,
                        JoinedAt = System.DateTimeOffset.UtcNow
                    };
                }
            }
            """;

        var result = Generate(Record(records), Npgsql, Snapshot);

        result.Diagnostics.Should().BeEmpty();
        Generated(result, "Sample_Domain_WorkspaceMember.SqlSchema.g.cs").Should()
            .Contain("public required global::System.Guid WorkspaceId { get; init; }")
            .And.Contain("public required string UserId { get; init; }")
            .And.NotContain(" Role ").And.NotContain("LeftAt");
        var constants = Constants(Generated(result, "Sample_Domain_WorkspaceMember.SqlMapper.g.cs"));
        constants["Select"].Should().Be(
            "SELECT \"Role\", left_at, \"Id\", \"WorkspaceId\", \"UserId\", \"JoinedAt\" FROM \"WorkspaceMembers\"");
        constants["FindByKey"].Should().EndWith("WHERE \"Id\" = @Id");
        CompileErrors(Record(records), Npgsql, Snapshot, usage).Should().BeEmpty();
    }

    [Fact]
    public void AStatementBuiltFromColumnTokens_IsRegisteredAndCheckedWithQuotedNames() {
        const string usage =
            """
            namespace Sample.Usage {
                using System.Collections.Generic;
                using System.Threading;
                using System.Threading.Tasks;
                using Elarion.Sql;
                using Sample.Domain;

                public static class Members {
                    public static Task<List<WorkspaceMember>> ForUser(ISqlSession db, string userId, CancellationToken ct) =>
                        db.QueryAsync<WorkspaceMember>($"{WorkspaceMember.Select} WHERE {WorkspaceMember.SqlColumns.UserId.Qualified} = {userId}", ct);
                }
            }
            """;
        const string text = "SELECT \"Id\", \"UserId\", \"Role\" FROM \"WorkspaceMembers\" WHERE \"WorkspaceMembers\".\"UserId\" = @p0";

        var undescribed = Generate(Record(Member), Npgsql, Snapshot, usage);
        undescribed.Diagnostics.Select(d => d.Id).Should().Equal("ELSQL041");
        RegisteredStatements(undescribed).Should().Equal(text);

        var described = Snapshot with {
            Statements = [
                new SchemaStatement {
                    Text = text,
                    Parameters = ["text"],
                    Columns = [
                        new SchemaStatementColumn { Name = "Id", Type = "uuid", Nullable = false },
                        new SchemaStatementColumn { Name = "UserId", Type = "text", Nullable = false },
                        new SchemaStatementColumn { Name = "Role", Type = "text", Nullable = false }
                    ]
                }
            ]
        };
        Generate(Record(Member), Npgsql, described, usage).Diagnostics.Should().BeEmpty();
    }

    [Fact]
    public void AQuotedRelationOnAnotherModulesReadSurface_IsAttributedToItsOwner() {
        const string modules =
            """
            namespace Acme.Billing {
                [Elarion.Abstractions.Modules.AppModule("Billing", Schema = "Billing")]
                [Elarion.Abstractions.Modules.ReadSurface("\"Billing\".\"Invoices\"")]
                public static partial class BillingModule;
            }

            namespace Acme.Reporting {
                using Elarion.Sql;

                [Elarion.Abstractions.Modules.AppModule("Reporting", Schema = "reporting")]
                public static partial class ReportingModule;

                [SqlRecord("Billing.Invoices")]
                public sealed partial record InvoiceRow {
                    public long Id { get; init; }
                }
            }
            """;

        var diagnostic = Generate(modules, null, null).Diagnostics.Should().ContainSingle().Which;

        diagnostic.Id.Should().Be("ELSQL045");
        diagnostic.GetMessage().Should().Contain("'Billing.Invoices'");
    }

    private static string Record(string body) {
        return $$"""
                 #nullable enable
                 namespace Sample.Domain {
                     using Elarion.Sql;

                     {{body}}
                 }
                 """;
    }

    // Every string constant of a generated file, by its name and the name of the type that declares it when that is
    // not the file's outermost type (Columns.UserId).
    private static Dictionary<string, string> Constants(string source) {
        var constants = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var declarator in CSharpSyntaxTree.ParseText(source).GetRoot().DescendantNodes().OfType<VariableDeclaratorSyntax>()) {
            if (declarator.Initializer?.Value is not LiteralExpressionSyntax literal
                || !literal.IsKind(SyntaxKind.StringLiteralExpression)) continue;

            var types = declarator.Ancestors().OfType<TypeDeclarationSyntax>().ToList();
            var name = types.Count > 1 ? types[0].Identifier.ValueText + "." + declarator.Identifier.ValueText : declarator.Identifier.ValueText;
            constants[name] = literal.Token.ValueText;
        }

        return constants;
    }

    private static IReadOnlyList<string> RegisteredStatements(GeneratorDriverRunResult result) {
        var catalog = result.GeneratedTrees.Single(tree => tree.FilePath.EndsWith("ElarionSqlStatements.g.cs", StringComparison.Ordinal));
        return [
            .. catalog.GetRoot().DescendantNodes().OfType<LiteralExpressionSyntax>()
                .Where(literal => literal.IsKind(SyntaxKind.StringLiteralExpression))
                .Select(literal => literal.Token.ValueText)
        ];
    }

    private static GeneratorDriverRunResult Generate(string source, string? assemblyAttribute, SchemaSnapshot? snapshot,
        string? usage = null) {
        return Driver(snapshot).RunGenerators(CreateCompilation(source, usage, assemblyAttribute), TestContext.Current.CancellationToken)
            .GetRunResult();
    }

    private static IReadOnlyList<Diagnostic> CompileErrors(string source, string? assemblyAttribute, SchemaSnapshot? snapshot,
        string? usage = null) {
        Driver(snapshot).RunGeneratorsAndUpdateCompilation(CreateCompilation(source, usage, assemblyAttribute), out var output,
            out var generatorDiagnostics, TestContext.Current.CancellationToken);
        generatorDiagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).Should().BeEmpty();
        return [.. output.GetDiagnostics(TestContext.Current.CancellationToken).Where(d => d.Severity == DiagnosticSeverity.Error)];
    }

    private static GeneratorDriver Driver(SchemaSnapshot? snapshot) {
        AdditionalText[] files = snapshot is null ? [] : [new InMemoryText("/app/" + SchemaSnapshot.FileName, snapshot.ToJson())];
        return CSharpGeneratorDriver.Create([new SqlRecordMapperGenerator().AsSourceGenerator()], files, ParseOptions);
    }

    private static string Generated(GeneratorDriverRunResult result, string fileName) {
        result.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).Should().BeEmpty();
        return result.GeneratedTrees
            .Single(tree => string.Equals(Path.GetFileName(tree.FilePath), fileName, StringComparison.Ordinal))
            .GetText()
            .ToString();
    }

    private static CSharpCompilation CreateCompilation(string source, string? usage, string? assemblyAttribute) {
        var trees = new List<SyntaxTree> { CSharpSyntaxTree.ParseText(source, ParseOptions) };
        if (usage is not null) trees.Add(CSharpSyntaxTree.ParseText(usage, ParseOptions));
        if (assemblyAttribute is not null) trees.Add(CSharpSyntaxTree.ParseText(assemblyAttribute, ParseOptions));

        var trustedPlatformAssemblies = (string?)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES");
        trustedPlatformAssemblies.Should().NotBeNull();
        return CSharpCompilation.Create(
            "SqlNamesGeneratorTests",
            trees,
            [
                .. trustedPlatformAssemblies!.Split(Path.PathSeparator).Select(path => SharedMetadataReferences.FromFile(path)),
                SharedMetadataReferences.FromFile(typeof(Sql.SqlRecordAttribute).Assembly.Location),
                SharedMetadataReferences.FromFile(typeof(Elarion.Paging.SortKeySet).Assembly.Location),
                SharedMetadataReferences.FromFile(typeof(Elarion.Abstractions.AppError).Assembly.Location),
                SharedMetadataReferences.FromFile(typeof(Npgsql.NpgsqlParameter).Assembly.Location)
            ],
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));
    }

    private static readonly CSharpParseOptions ParseOptions = new(LanguageVersion.Preview);

    private sealed class InMemoryText(string path, string text) : AdditionalText {
        public override string Path => path;

        public override SourceText GetText(CancellationToken cancellationToken = default) {
            return SourceText.From(text);
        }
    }
}
