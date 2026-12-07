using AwesomeAssertions;
using Elarion.Migrations;
using Elarion.Sql.Generators;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Text;
using Xunit;

namespace Elarion.Tests.Generators;

/// <summary>
/// The archive tables of spec 0028 in the generator: the statement texts it emits for a record with <c>[SqlArchive]</c>,
/// the rules of the attribute (ELSQL031), the drift check of the archive table against its live table (ELSQL032,
/// ELSQL033) and of the columns a move would lose (ELSQL034), and the calls that do not build.
/// </summary>
public sealed class SqlArchiveGeneratorTests {
    private const string NpgsqlAssemblyAttribute =
        "[assembly: Elarion.Sql.UseElarionSql(Provider = Elarion.Sql.SqlProvider.Npgsql)]";

    private const string ScriptText = "CREATE TABLE orders (id uuid PRIMARY KEY);\n";

    private static readonly string ScriptChecksum = Checksum(ScriptText);

    private const string Order =
        """
        [SqlRecord("orders")]
        [SqlArchive]
        public sealed partial record Order {
            [SqlKey] public required System.Guid Id { get; init; }
            public required string Customer { get; init; }
            public string? Note { get; init; }
            [SqlVersion] public int Version { get; init; }
        }
        """;

    private static IReadOnlyList<SchemaColumn> LiveColumns => [
        new SchemaColumn { Name = "id", Type = "uuid" },
        new SchemaColumn { Name = "customer", Type = "text" },
        new SchemaColumn { Name = "note", Type = "text", Nullable = true },
        new SchemaColumn { Name = "version", Type = "int4" }
    ];

    private static IReadOnlyList<SchemaColumn> ArchiveColumns => [
        .. LiveColumns,
        new SchemaColumn { Name = "archived_at", Type = "timestamptz" },
        new SchemaColumn { Name = "archived_by", Type = "text", Nullable = true }
    ];

    // ---- What is emitted -------------------------------------------------------------------------------

    [Fact]
    public void AMatchingArchiveTable_HasNoDiagnostic_AndTheMapperCarriesItsStatements() {
        var result = Generate(Record(Order), Snapshot());

        result.Diagnostics.Should().BeEmpty();
        var mapper = Generated(result, "Sample_Domain_Order.SqlMapper.g.cs");
        mapper.Should().Contain("public const string ArchiveTableName = \"orders_archive\";");
        mapper.Should().Contain("\"id, customer, note, version\"");
        mapper.Should().Contain("\"id = @id\"");
        mapper.Should().Contain("\"version = @version\"");
        var archive = Generated(result, "Sample_Domain_Order.SqlArchive.g.cs");
        archive.Should().Contain("public static class OrderSqlArchiveStatements");
        archive.Should().Contain("public sealed partial record OrderArchived(global::Sample.Domain.Order Order, global::System.DateTimeOffset ArchivedAt, string? ArchivedBy)");
        archive.Should().NotContain("PurgeExpiredAsync");
        Generated(result, "Sample_Domain_Order.SqlRecord.g.cs")
            .Should().Contain("global::Elarion.Sql.ISqlArchivableRecord<Order>");
    }

    [Fact]
    public void TheArchiveTable_IsNamedAfterTheTable_OrByTheAttribute() {
        var result = Generate(Record(
            """
            [SqlRecord("sales.orders")]
            [SqlArchive]
            public sealed partial record Order { [SqlKey] public required System.Guid Id { get; init; } }

            [SqlRecord("lines")]
            [SqlArchive("line_history", RetentionDays = 90)]
            public sealed partial record Line { [SqlKey] public required System.Guid Id { get; init; } }
            """), snapshot: null);

        result.Diagnostics.Should().BeEmpty();
        Generated(result, "Sample_Domain_Order.SqlMapper.g.cs")
            .Should().Contain("public const string ArchiveTableName = \"sales.orders_archive\";");
        Generated(result, "Sample_Domain_Line.SqlMapper.g.cs")
            .Should().Contain("public const string ArchiveTableName = \"line_history\";")
            .And.Contain("global::System.TimeSpan.FromDays(90)");
        Generated(result, "Sample_Domain_Line.SqlArchive.g.cs").Should().Contain("PurgeExpiredAsync");
    }

    [Fact]
    public void AMove_CopiesNoSystemColumn_AndARestore_WritesBackNoValueTheDatabaseAssignsOutsideTheKey() {
        var result = Generate(Record(
            """
            [SqlRecord("events")]
            [SqlArchive]
            public sealed partial record Event {
                [SqlKey, SqlGenerated] public long Id { get; init; }
                public required string Name { get; init; }
                [SqlGenerated] public int NameLength { get; init; }
                [SqlColumn("xmin"), SqlVersion, SqlGenerated] public uint Version { get; init; }
            }
            """), snapshot: null, NpgsqlAssemblyAttribute);

        result.Diagnostics.Should().BeEmpty();
        var mapper = Generated(result, "Sample_Domain_Event.SqlMapper.g.cs");
        // Selected: every column; moved: but xmin; restored: but the computed column; a generated key is overridden.
        mapper.Should().Contain("\"id, name, name_length, xmin\",");
        mapper.Should().Contain("\"id, name, name_length\",");
        mapper.Should().Contain("\"id, name\",");
        mapper.Should().Contain("        true,");
    }

    [Fact]
    public void TheTexts_MoveOnPostgreSqlInOneStatement_AndElsewhereByACopyAndADelete() {
        var texts = new Sql.SqlArchiveTexts("orders", "orders_archive", "id, name, xmin", "id, name", "id", true,
            "id = @id", "xmin = @xmin");

        texts.ArchiveByKey.Should().Be(
            "WITH moved AS (DELETE FROM orders WHERE id = @id RETURNING id, name) INSERT INTO orders_archive "
            + "(id, name, archived_at, archived_by) SELECT id, name, @archived_at, @archived_by FROM moved");
        texts.CopyToArchiveByKeyAndVersion.Should().Be(
            "INSERT INTO orders_archive (id, name, archived_at, archived_by) SELECT id, name, @archived_at, @archived_by "
            + "FROM orders WHERE id = @id AND xmin = @xmin");
        texts.DeleteByKey.Should().Be("DELETE FROM orders WHERE id = @id");
        texts.RestoreByKey.Should().Be(
            "WITH moved AS (DELETE FROM orders_archive WHERE id = @id RETURNING id) INSERT INTO orders (id) "
            + "OVERRIDING SYSTEM VALUE SELECT id FROM moved");
        texts.CopyFromArchiveByKey.Should().Be("INSERT INTO orders (id) SELECT id FROM orders_archive WHERE id = @id");
        texts.FindArchivedByKey.Should().Be(
            "SELECT id, name, xmin, archived_at, archived_by FROM orders_archive WHERE id = @id ORDER BY archived_at DESC");
        texts.InsertArchived.Should().Be(
            "INSERT INTO orders_archive (id, name, archived_at, archived_by) VALUES (@id, @name, @archived_at, @archived_by)");
        texts.Purge.Should().Be("DELETE FROM orders_archive WHERE archived_at < @archived_before");
    }

    // ---- ELSQL031 --------------------------------------------------------------------------------------

    [Theory]
    [InlineData("""[SqlRecord("orders")] [SqlArchive] public sealed partial record Order { public required string Name { get; init; } }""",
        "has no [SqlKey]")]
    [InlineData("""[SqlRecord("orders")] [SqlArchive] public sealed partial record Order { [SqlKey] public required System.Guid Id { get; init; } public System.DateTimeOffset ArchivedAt { get; init; } }""",
        "maps the column 'archived_at'")]
    [InlineData("""[SqlRecord("orders")] [SqlArchive("orders")] public sealed partial record Order { [SqlKey] public required System.Guid Id { get; init; } }""",
        "the archive table is the record's own table")]
    [InlineData("""[SqlRecord("orders")] [SqlArchive(RetentionDays = -1)] public sealed partial record Order { [SqlKey] public required System.Guid Id { get; init; } }""",
        "RetentionDays is negative")]
    public void AnArchiveTheRecordCannotHave_IsELSQL031_AndEmitsNoArchive(string record, string reason) {
        var result = Generate(Record(record), snapshot: null);

        var diagnostic = result.Diagnostics.Should().ContainSingle().Which;
        diagnostic.Id.Should().Be("ELSQL031");
        diagnostic.GetMessage().Should().Contain(reason);
        result.GeneratedTrees.Should().NotContain(tree => tree.FilePath.EndsWith(".SqlArchive.g.cs", StringComparison.Ordinal));
    }

    // ---- The drift check -------------------------------------------------------------------------------

    [Fact]
    public void AnArchiveTableTheSnapshotLacks_IsELSQL032() {
        var result = Generate(Record(Order), Snapshot(archive: null));

        var diagnostic = result.Diagnostics.Should().ContainSingle().Which;
        diagnostic.Id.Should().Be("ELSQL032");
        diagnostic.GetMessage().Should().Contain("CREATE TABLE orders_archive (LIKE orders");
    }

    public static TheoryData<string, string> Mismatches => new() {
        { "missing column", "has no column 'note', which 'public.orders' has" },
        { "other type", "has the column 'customer' of type 'varchar', and 'public.orders' has it of type 'text'" },
        { "nullable copy", "has the column 'customer' nullable, and 'public.orders' has it NOT NULL" },
        { "not-null copy", "has the column 'note' NOT NULL, and 'public.orders' has it nullable" },
        { "identity copy", "has the column 'version' as an identity or computed column" },
        { "no archived_at", "has no column 'archived_at'" },
        { "nullable archived_at", "allows NULL in 'archived_at'" },
        { "text archived_at", "has the column 'archived_at' of type 'text', which does not hold an instant" },
        { "no archived_by", "has no column 'archived_by'" },
        { "extra not null", "has the column 'reason', which 'public.orders' does not have, NOT NULL and without a default" },
        { "primary key", "has a primary key or a unique key, on which archiving can fail" }
    };

    [Theory]
    [MemberData(nameof(Mismatches))]
    public void AnArchiveTableThatDoesNotMatchItsLiveTable_IsELSQL033(string change, string reason) {
        var columns = ArchiveColumns.ToList();
        IReadOnlyList<string> primaryKey = [];
        switch (change) {
            case "missing column": columns.RemoveAll(c => c.Name == "note"); break;
            case "other type": Replace("customer", c => new SchemaColumn { Name = c.Name, Type = "varchar" }); break;
            case "nullable copy": Replace("customer", c => new SchemaColumn { Name = c.Name, Type = c.Type, Nullable = true }); break;
            case "not-null copy": Replace("note", c => new SchemaColumn { Name = c.Name, Type = c.Type }); break;
            case "identity copy": Replace("version", c => new SchemaColumn { Name = c.Name, Type = c.Type, Identity = true }); break;
            case "no archived_at": columns.RemoveAll(c => c.Name == "archived_at"); break;
            case "nullable archived_at": Replace("archived_at", c => new SchemaColumn { Name = c.Name, Type = c.Type, Nullable = true }); break;
            case "text archived_at": Replace("archived_at", c => new SchemaColumn { Name = c.Name, Type = "text" }); break;
            case "no archived_by": columns.RemoveAll(c => c.Name == "archived_by"); break;
            case "extra not null": columns.Add(new SchemaColumn { Name = "reason", Type = "text" }); break;
            case "primary key": primaryKey = ["id"]; break;
        }

        var result = Generate(Record(Order), Snapshot(new SchemaTable {
            Schema = "public", Name = "orders_archive", Columns = columns, PrimaryKey = primaryKey
        }));

        var diagnostic = result.Diagnostics.Should().ContainSingle().Which;
        diagnostic.Id.Should().Be("ELSQL033");
        diagnostic.GetMessage().Should().Contain(reason);

        void Replace(string name, Func<SchemaColumn, SchemaColumn> change) {
            var index = columns.FindIndex(c => c.Name == name);
            columns[index] = change(columns[index]);
        }
    }

    [Fact]
    public void AnArchiveColumnOfItsOwn_IsAllowed_WhenNullableOrWithADefault() {
        var result = Generate(Record(Order), Snapshot(new SchemaTable {
            Schema = "public", Name = "orders_archive",
            Columns = [
                .. ArchiveColumns,
                new SchemaColumn { Name = "reason", Type = "text", Nullable = true },
                new SchemaColumn { Name = "erased", Type = "bool", Default = "false" }
            ]
        }));

        result.Diagnostics.Should().BeEmpty();
    }

    [Fact]
    public void ALiveColumnTheRecordDoesNotMap_IsELSQL034_UnlessARecordFromTheSchemaOmitsIt() {
        var live = new SchemaTable {
            Schema = "public", Name = "orders", PrimaryKey = ["id"],
            Columns = [.. LiveColumns, new SchemaColumn { Name = "legacy", Type = "text", Nullable = true }]
        };
        var archive = new SchemaTable {
            Schema = "public", Name = "orders_archive",
            Columns = [.. ArchiveColumns, new SchemaColumn { Name = "legacy", Type = "text", Nullable = true }]
        };

        var declared = Generate(Record(Order), Snapshot(archive, live));
        var omitted = Generate(Record(
            """
            [SqlRecord("orders", FromSchema = true, Omit = ["legacy"])]
            [SqlArchive]
            public sealed partial record Order;
            """), Snapshot(archive, live));

        var diagnostic = declared.Diagnostics.Should().ContainSingle().Which;
        diagnostic.Id.Should().Be("ELSQL034");
        diagnostic.GetMessage().Should().Contain("does not map the column 'legacy' of 'public.orders'");
        omitted.Diagnostics.Should().BeEmpty();
    }

    [Fact]
    public void AStaleSnapshot_ChecksNoArchiveTable() {
        var result = Generate(Record(Order), Snapshot(archive: null), scripts: [("V2__more.sql", "SELECT 1;")]);

        result.Diagnostics.Select(d => d.Id).Should().Equal("ELSQL027");
    }

    // ---- What does not build ---------------------------------------------------------------------------

    [Theory]
    [InlineData("await db.ArchiveAsync(country, stamp);", "a row's version is compared only for a record with one")]
    [InlineData("await CountryArchived.PurgeExpiredAsync(db, System.DateTimeOffset.UtcNow);", "a purge needs a retention period")]
    [InlineData("await db.ArchiveWhereAsync<Widget>($\"id = {1}\", stamp);", "a record without an archive has no archive")]
    [InlineData("await db.FindArchivedAsync(Widget.ByKey(System.Guid.Empty));", "a record without an archive has no archive")]
    public void ACallTheRecordDoesNotHave_DoesNotBuild(string call, string because) {
        const string records =
            """
            [SqlRecord("countries")]
            [SqlArchive]
            public sealed partial record Country {
                [SqlKey] public required string Code { get; init; }
                public required string Name { get; init; }
            }

            [SqlRecord("widgets")]
            public sealed partial record Widget { [SqlKey] public required System.Guid Id { get; init; } }
            """;
        var usage =
            $$"""
              namespace Sample.Domain {
                  using Elarion.Sql;

                  public static class Usage {
                      public static async System.Threading.Tasks.Task Run(ISqlSession db, Country country, SqlArchiveStamp stamp) {
                          {{call}}
                      }
                  }
              }
              """;

        CompileErrors(Record(records), usage).Should().NotBeEmpty(because);
    }

    [Fact]
    public void TheCallsARecordHas_Build() {
        var usage =
            """
            namespace Sample.Domain {
                using Elarion.Sql;

                public static class Usage {
                    public static async System.Threading.Tasks.Task Run(ISqlSession db, Order order, SqlArchiveStamp stamp) {
                        bool moved = await db.ArchiveAsync(Order.ByKey(order.Id), stamp);
                        Elarion.Abstractions.Result compared = await db.ArchiveAsync(order, stamp);
                        bool restored = await db.RestoreAsync(Order.ByKey(order.Id));
                        System.Collections.Generic.IReadOnlyList<OrderArchived> archived = await db.FindArchivedAsync(Order.ByKey(order.Id));
                        int children = await db.ArchiveWhereAsync<Order>($"customer = {order.Customer}", stamp);
                        int back = await db.RestoreWhereAsync<Order>($"customer = {order.Customer}");
                        var rows = await db.QueryAsync<OrderArchived>($"{OrderArchived.Select} WHERE archived_by = {"ada"}");
                        Order first = rows[0].Order;
                    }
                }
            }
            """;

        CompileErrors(Record(Order), usage).Should().BeEmpty();
    }

    // ---- Helpers ---------------------------------------------------------------------------------------

    private static SchemaSnapshot Snapshot(SchemaTable? archive = null, SchemaTable? live = null) {
        return SnapshotWith(live ?? new SchemaTable { Schema = "public", Name = "orders", Columns = LiveColumns, PrimaryKey = ["id"] },
            archive);
    }

    private static SchemaSnapshot Snapshot() {
        return SnapshotWith(new SchemaTable { Schema = "public", Name = "orders", Columns = LiveColumns, PrimaryKey = ["id"] },
            new SchemaTable { Schema = "public", Name = "orders_archive", Columns = ArchiveColumns });
    }

    private static SchemaSnapshot SnapshotWith(SchemaTable live, SchemaTable? archive) {
        return new SchemaSnapshot {
            Provider = "postgresql",
            DefaultSchema = "public",
            Streams = [
                new SchemaSnapshotStream {
                    HistoryTable = "elarion_schema_history",
                    Steps = [new SchemaSnapshotStep("sql", "1", "V1__create_orders.sql", ScriptChecksum)]
                }
            ],
            Tables = archive is null ? [live] : [live, archive]
        };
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

    private static GeneratorDriverRunResult Generate(string source, SchemaSnapshot? snapshot,
        string? assemblyAttribute = null, IReadOnlyList<(string Name, string Text)>? scripts = null) {
        return Driver(snapshot, scripts).RunGenerators(CreateCompilation(source, null, assemblyAttribute)).GetRunResult();
    }

    private static IReadOnlyList<Diagnostic> CompileErrors(string source, string usage) {
        Driver(null, null).RunGeneratorsAndUpdateCompilation(
            CreateCompilation(source, usage, NpgsqlAssemblyAttribute), out var output, out var generatorDiagnostics);
        generatorDiagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).Should().BeEmpty();
        return [.. output.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error)];
    }

    private static GeneratorDriver Driver(SchemaSnapshot? snapshot, IReadOnlyList<(string Name, string Text)>? scripts) {
        var files = new List<AdditionalText>();
        if (snapshot is not null) files.Add(new InMemoryText("/app/" + SchemaSnapshot.FileName, snapshot.ToJson()));
        foreach (var (name, content) in (scripts ?? []).Prepend(("V1__create_orders.sql", ScriptText)))
            files.Add(new InMemoryText("/app/Migrations/" + name, content));

        return CSharpGeneratorDriver.Create(
            [new SqlRecordMapperGenerator().AsSourceGenerator()], files, ParseOptions);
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
        if (!string.IsNullOrEmpty(assemblyAttribute)) trees.Add(CSharpSyntaxTree.ParseText(assemblyAttribute, ParseOptions));

        return CSharpCompilation.Create(
            "SqlArchiveGeneratorTests",
            trees,
            CreateMetadataReferences(),
            new CSharpCompilationOptions(
                OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));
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
            SharedMetadataReferences.FromFile(typeof(Elarion.Abstractions.AppError).Assembly.Location),
            SharedMetadataReferences.FromFile(typeof(Npgsql.NpgsqlParameter).Assembly.Location),
            SharedMetadataReferences.FromFile(typeof(Microsoft.Extensions.DependencyInjection.IServiceCollection)
                .Assembly.Location),
            SharedMetadataReferences.FromFile(
                typeof(Microsoft.Extensions.DependencyInjection.Extensions.ServiceCollectionDescriptorExtensions)
                    .Assembly.Location)
        ];
    }

    private static string Checksum(string text) {
        return Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(text)));
    }

    private sealed class InMemoryText(string path, string text) : AdditionalText {
        public override string Path { get; } = path;

        public override SourceText GetText(CancellationToken cancellationToken = default) {
            return SourceText.From(text);
        }
    }
}
