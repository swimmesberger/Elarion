using AwesomeAssertions;
using Elarion.Migrations;
using Elarion.Sql.Generators;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Text;
using Xunit;

namespace Elarion.Tests.Generators;

/// <summary>
/// Rows and children by keys (spec 0030) in the generator: the texts and members it emits for a keyed record and for a
/// record with <c>[SqlForeignKey]</c>, the rules of the attribute (ELSQL035), the check of a foreign-key column against
/// its parent's key column in the schema snapshot (ELSQL036), and the calls that build and do not.
/// </summary>
public sealed class SqlRelatedRowsGeneratorTests {
    private const string NpgsqlAssemblyAttribute =
        "[assembly: Elarion.Sql.UseElarionSql(Provider = Elarion.Sql.SqlProvider.Npgsql)]";

    private const string ScriptText = "CREATE TABLE orders (id uuid PRIMARY KEY);\n";

    private static readonly string ScriptChecksum = Checksum(ScriptText);

    private const string Records =
        """
        [SqlRecord("orders")]
        public sealed partial record Order {
            [SqlKey] public required System.Guid Id { get; init; }
            public required string Customer { get; init; }
        }

        [SqlRecord("order_lines")]
        public sealed partial record OrderLine {
            [SqlKey] [SqlForeignKey(typeof(Order))] public required System.Guid OrderId { get; init; }
            [SqlKey] public required int Line { get; init; }
            public required string Sku { get; init; }
        }
        """;

    // ---- Rows by keys ----------------------------------------------------------------------------------

    [Fact]
    public void AKeyedRecord_GetsTheRowsByKeysTexts_AndAKeyFactoryForASetWhenItsKeyIsOneColumn() {
        var result = Generate(Record(Records), snapshot: null);

        result.Diagnostics.Should().BeEmpty();
        var order = Generated(result, "Sample_Domain_Order.SqlMapper.g.cs");
        order.Should().Contain("public const string FindByKeys = \"SELECT id, customer FROM orders WHERE id = ANY(@id) ORDER BY id\";");
        order.Should().Contain("public const string FindByKeysListPrefix = \"SELECT id, customer FROM orders WHERE id IN (\";");
        order.Should().Contain("public const string FindByKeysListSuffix = \") ORDER BY id\";");
        order.Should().Contain("KeysStatement");
        // ADR-0179: the keys hold the values, which the statement binds as its array parameter as they are.
        order.Should().Contain("if (!keys.TryGetValues<global::System.Guid>(out var values))")
            .And.Contain("parameter0.Value = values;");
        Generated(result, "Sample_Domain_Order.SqlRecord.g.cs")
            .Should().Contain("public static global::Elarion.Sql.SqlKeys<global::Sample.Domain.OrderSqlKey> ByKeys(global::System.Collections.Generic.IEnumerable<global::System.Guid> values)")
            .And.Contain("FindManyAsync");

        var line = Generated(result, "Sample_Domain_OrderLine.SqlMapper.g.cs");
        line.Should().Contain(
            "\"SELECT order_id, line, sku FROM order_lines WHERE (order_id, line) IN (SELECT * FROM unnest(@order_id, @line)) ORDER BY order_id, line\"");
        line.Should().Contain("\"SELECT order_id, line, sku FROM order_lines WHERE (order_id, line) IN (VALUES \"");
        Generated(result, "Sample_Domain_OrderLine.SqlRecord.g.cs").Should().NotContain("ByKeys(");
    }

    [Fact]
    public void AKeyOfAPostgreSqlType_BindsItsArrayAsThatType() {
        var result = Generate(Record(
            """
            [SqlRecord("tags")]
            public sealed partial record Tag {
                [SqlKey, SqlColumn(TypeName = "citext")] public required string Name { get; init; }
            }
            """), snapshot: null, NpgsqlAssemblyAttribute);

        result.Diagnostics.Should().BeEmpty();
        Generated(result, "Sample_Domain_Tag.SqlMapper.g.cs").Should().Contain("DataTypeName = \"citext[]\";");
    }

    // ---- Children by keys ------------------------------------------------------------------------------

    [Fact]
    public void AForeignKey_IsEmittedOnTheChild_WithItsStatementAndHowAChildNamesItsParent() {
        var result = Generate(Record(Records), snapshot: null);

        result.Diagnostics.Should().BeEmpty();
        var foreignKeys = Generated(result, "Sample_Domain_OrderLine.SqlForeignKeys.g.cs");
        foreignKeys.Should().Contain("public static class ForeignKeys");
        foreignKeys.Should().Contain(
            "public static global::Elarion.Sql.SqlForeignKey<global::Sample.Domain.OrderLine, global::Sample.Domain.Order, global::Sample.Domain.OrderSqlKey> Order { get; }");
        foreignKeys.Should().Contain(
            "\"SELECT order_id, line, sku FROM order_lines WHERE order_id = ANY(@order_id) ORDER BY order_id, line\"");
        foreignKeys.Should().Contain("parentKey = new global::Sample.Domain.OrderSqlKey(value0);");
        result.GeneratedTrees.Should().NotContain(tree => tree.FilePath.EndsWith("Order.SqlForeignKeys.g.cs", StringComparison.Ordinal)
                                                          && !tree.FilePath.EndsWith("OrderLine.SqlForeignKeys.g.cs", StringComparison.Ordinal));
    }

    [Fact]
    public void AForeignKeyToACompositeKey_NamesItsColumnsInTheKeysOrder_AndANullableOneBelongsToNoParentWhenNull() {
        var result = Generate(Record(
            Records + """

                      [SqlRecord("line_notes")]
                      public sealed partial record LineNote {
                          [SqlForeignKey(typeof(OrderLine), Name = "Line")] public System.Guid? OrderId { get; init; }
                          [SqlForeignKey(typeof(OrderLine), Name = "Line")] public int? LineNumber { get; init; }
                          public required string Text { get; init; }
                      }
                      """), snapshot: null);

        result.Diagnostics.Should().BeEmpty();
        var foreignKeys = Generated(result, "Sample_Domain_LineNote.SqlForeignKeys.g.cs");
        foreignKeys.Should().Contain("WHERE (order_id, line_number) IN (SELECT * FROM unnest(@order_id, @line_number))\"");
        foreignKeys.Should().Contain("if (child.OrderId is not { } value0) {");
        foreignKeys.Should().Contain("parentKey = new global::Sample.Domain.OrderLineSqlKey(value0, value1);");
        foreignKeys.Should().NotContain("ORDER BY", "a child without a key comes in the database's order");
    }

    [Fact]
    public void AParentFromTheSchema_LendsItsKeyFromTheSnapshot() {
        var result = Generate(Record(
            """
            [SqlRecord("orders", FromSchema = true)]
            public sealed partial record Order;

            [SqlRecord("order_lines")]
            public sealed partial record OrderLine {
                [SqlKey] public required System.Guid Id { get; init; }
                [SqlForeignKey(typeof(Order))] public required System.Guid OrderId { get; init; }
            }
            """), Snapshot(orderIdType: "uuid"));

        result.Diagnostics.Should().BeEmpty();
        Generated(result, "Sample_Domain_OrderLine.SqlForeignKeys.g.cs").Should().Contain("global::Sample.Domain.OrderSqlKey");
    }

    // ---- ELSQL035 --------------------------------------------------------------------------------------

    public static TheoryData<string, string> Misplaced => new() {
        {
            """[SqlForeignKey(typeof(System.Version))] public required System.Guid OrderId { get; init; }""",
            "'System.Version' is not a [SqlRecord] of this project"
        },
        {
            """[SqlForeignKey(typeof(Unkeyed))] public required System.Guid OrderId { get; init; }""",
            "'Sample.Domain.Unkeyed' has no [SqlKey]"
        },
        {
            """[SqlForeignKey(typeof(Order))] public required string OrderId { get; init; }""",
            "'OrderId' of type 'string' references the key 'Id' of 'Sample.Domain.Order' of type 'System.Guid'"
        },
        {
            """[SqlForeignKey(typeof(OrderLine))] public required System.Guid OrderId { get; init; }""",
            "has a key of 2 columns, and 1 property name the foreign key 'OrderLine'"
        },
        {
            """[SqlForeignKey(typeof(Order))] public required System.Guid OrderId { get; init; } [SqlForeignKey(typeof(Order))] public required System.Guid OtherId { get; init; }""",
            "has a key of 1 column, and 2 properties name the foreign key 'Order'"
        },
        {
            """[SqlForeignKey(typeof(Order)), SqlJson] public required System.Guid[] OrderId { get; init; }""",
            "'OrderId' is a JSON column, and a key is neither"
        },
        {
            """[SqlForeignKey(typeof(Order)), SqlIgnore] public System.Guid OrderId { get; init; }""",
            "'OrderId' is not a column of its own"
        },
        {
            """[SqlForeignKey(typeof(Order), Name = "class")] public required System.Guid OrderId { get; init; }""",
            "its name 'class' is not a member name"
        },
        {
            """[SqlForeignKey(typeof(Order), Name = "Mixed")] public required System.Guid OrderId { get; init; } [SqlForeignKey(typeof(Unkeyed), Name = "Mixed")] public required System.Guid OtherId { get; init; }""",
            "reference different records"
        },
        {
            """[SqlForeignKey(typeof(Kinded))] [SqlEnum(SqlEnumStorage.Number)] public required Kind KindId { get; init; }""",
            "'KindId' of type 'Sample.Domain.Kind' references the key 'Kind' of 'Sample.Domain.Kinded'"
        }
    };

    [Theory]
    [MemberData(nameof(Misplaced))]
    public void AForeignKeyThatCannotBeResolved_IsELSQL035_AndEmitsNoForeignKey(string property, string reason) {
        var result = Generate(Record(
            Records + $$"""

                        [SqlRecord("unkeyed")]
                        public sealed partial record Unkeyed { public required System.Guid Id { get; init; } }

                        public enum Kind { A, B }

                        [SqlRecord("kinded")]
                        public sealed partial record Kinded { [SqlKey] public required Kind Kind { get; init; } }

                        [SqlRecord("children")]
                        public sealed partial record Child {
                            [SqlKey] public required System.Guid Id { get; init; }
                            {{property}}
                        }
                        """), snapshot: null);

        var diagnostic = result.Diagnostics.Should().ContainSingle().Which;
        diagnostic.Id.Should().Be("ELSQL035");
        diagnostic.GetMessage().Should().Contain(reason);
        result.GeneratedTrees.Should().NotContain(tree => tree.FilePath.EndsWith("Child.SqlForeignKeys.g.cs", StringComparison.Ordinal));
    }

    [Fact]
    public void AMemberNamedLikeAGeneratedOne_IsELSQL011() {
        var result = Generate(Record(
            """
            [SqlRecord("orders")]
            public sealed partial record Order {
                [SqlKey] public required System.Guid Id { get; init; }
                public static int ByKeys => 0;
                public static int ForeignKeys => 0;
            }
            """), snapshot: null);

        result.Diagnostics.Select(d => d.Id).Should().Equal("ELSQL011", "ELSQL011");
    }

    // ---- ELSQL036 --------------------------------------------------------------------------------------

    [Fact]
    public void AForeignKeyColumnOfTheParentKeysType_HasNoDiagnostic() {
        var result = Generate(Record(Children), Snapshot(orderIdType: "uuid"));

        result.Diagnostics.Should().BeEmpty();
    }

    [Fact]
    public void AForeignKeyColumnOfAnotherTypeThanTheParentKeyColumn_IsELSQL036() {
        var result = Generate(Record(Children), Snapshot(orderIdType: "uuid", keyType: "int4", foreignKeyType: "int8"));

        var diagnostic = result.Diagnostics.Should().ContainSingle().Which;
        diagnostic.Id.Should().Be("ELSQL036");
        diagnostic.GetMessage().Should().Contain(
            "the column 'public.counters_log.counter_id' has the type 'int8', and the key column 'public.counters.id' it references has the type 'int4'");
    }

    [Fact]
    public void AStaleSnapshot_ChecksNoForeignKeyColumn() {
        var result = Generate(Record(Children), Snapshot(orderIdType: "uuid", keyType: "int4", foreignKeyType: "int8"),
            scripts: [("V2__more.sql", "SELECT 1;")]);

        result.Diagnostics.Select(d => d.Id).Should().Equal("ELSQL027");
    }

    private const string Children =
        """
        [SqlRecord("counters")]
        public sealed partial record Counter { [SqlKey] public required long Id { get; init; } }

        [SqlRecord("counters_log")]
        public sealed partial record CounterLog {
            [SqlKey] public required System.Guid Id { get; init; }
            [SqlForeignKey(typeof(Counter))] public required long CounterId { get; init; }
        }
        """;

    // ---- What builds and what does not -----------------------------------------------------------------

    [Fact]
    public void TheCallsOfRowsAndChildrenByKeys_Build() {
        var usage =
            """
            namespace Sample.Domain {
                using Elarion.Sql;
                using System.Collections.Generic;

                public static class Usage {
                    public static async System.Threading.Tasks.Task Run(ISqlSession db, List<Order> orders, Order order, List<System.Guid> ids) {
                        List<Order> found = await db.FindManyAsync(Order.ByKeys(ids));
                        List<Order> held = await db.FindManyAsync(Order.ByKeys(ids), Elarion.Abstractions.Coordination.RowLockMode.NoKeyUpdate);
                        List<OrderLine> lines = await db.FindManyAsync([OrderLine.ByKey(order.Id, 1)]);
                        SqlChildren<Order, OrderSqlKey, OrderLine> children = await db.FindChildrenAsync(OrderLine.ForeignKeys.Order, orders);
                        var byKeys = await db.FindChildrenAsync(OrderLine.ForeignKeys.Order, Order.ByKeys(ids));
                        IReadOnlyList<OrderLine> ofOne = children.Of(order);
                        var grouped = OrderLine.ForeignKeys.Order.Group(lines);
                    }
                }
            }
            """;

        CompileErrors(Record(Records), usage).Should().BeEmpty();
    }

    [Theory]
    [InlineData("await db.FindChildrenAsync(OrderLine.ForeignKeys.Order, lines);", "the parents of a foreign key are its parent's rows")]
    [InlineData("await db.FindManyAsync(Order.ByKeys(new[] { 1 }));", "a key factory takes the key's type")]
    [InlineData("await db.FindManyAsync(new[] { OrderLine.ByKey(System.Guid.Empty, 1) }, Elarion.Abstractions.Coordination.RowLockMode.Update, 1);", "no such overload")]
    [InlineData("OrderLine.ByKeys(new System.Guid[0]);", "a composite key has no key factory for a set")]
    public void ACallThatDoesNotFit_DoesNotBuild(string call, string because) {
        var usage =
            $$"""
              namespace Sample.Domain {
                  using Elarion.Sql;
                  using System.Collections.Generic;

                  public static class Usage {
                      public static async System.Threading.Tasks.Task Run(ISqlSession db, List<OrderLine> lines) {
                          {{call}}
                      }
                  }
              }
              """;

        CompileErrors(Record(Records), usage).Should().NotBeEmpty(because);
    }

    // ---- Helpers ---------------------------------------------------------------------------------------

    private static SchemaSnapshot Snapshot(string orderIdType, string keyType = "int8", string foreignKeyType = "int8") {
        return new SchemaSnapshot {
            Provider = "postgresql",
            DefaultSchema = "public",
            Streams = [
                new SchemaSnapshotStream {
                    HistoryTable = "elarion_schema_history",
                    Steps = [new SchemaSnapshotStep("sql", "1", "V1__create_orders.sql", ScriptChecksum)]
                }
            ],
            Tables = [
                new SchemaTable {
                    Schema = "public", Name = "orders", PrimaryKey = ["id"],
                    Columns = [new SchemaColumn { Name = "id", Type = "uuid" }]
                },
                new SchemaTable {
                    Schema = "public", Name = "order_lines", PrimaryKey = ["id"],
                    Columns = [
                        new SchemaColumn { Name = "id", Type = "uuid" },
                        new SchemaColumn { Name = "order_id", Type = orderIdType }
                    ]
                },
                new SchemaTable {
                    Schema = "public", Name = "counters", PrimaryKey = ["id"],
                    Columns = [new SchemaColumn { Name = "id", Type = keyType }]
                },
                new SchemaTable {
                    Schema = "public", Name = "counters_log", PrimaryKey = ["id"],
                    Columns = [
                        new SchemaColumn { Name = "id", Type = "uuid" },
                        new SchemaColumn { Name = "counter_id", Type = foreignKeyType }
                    ]
                }
            ]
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
            "SqlRelatedRowsGeneratorTests",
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
