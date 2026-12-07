using AwesomeAssertions;
using Elarion.Sql.Generators;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Xunit;

namespace Elarion.Tests.Generators;

/// <summary>
/// The sortable columns the SQL record generator writes on a record (spec 0031): which columns get one, what each
/// stores, the reserved name, and which sorts do not build.
/// </summary>
public sealed class SqlSortColumnsGeneratorTests {
    private const string Records =
        """
        #nullable enable
        namespace Sample.Domain {
            using Elarion.Sql;

            public enum OrderStatus { Draft = 0, Shipped = 1 }

            [SqlEnum(SqlEnumStorage.Number)]
            public enum Priority { Low = 1, High = 2 }

            public readonly record struct OrderId(System.Guid Value) : ISqlConverter<OrderId, System.Guid> {
                public static System.Guid ToProvider(OrderId value) => value.Value;
                public static OrderId FromProvider(System.Guid value) => new(value);
            }

            public sealed record Money(decimal Amount, string Currency);

            public sealed record Meta(string Source);

            [SqlRecord("orders")]
            public sealed partial record Order {
                [SqlKey] public required OrderId Id { get; init; }
                public required string Customer { get; init; }
                public required OrderStatus Status { get; init; }
                public Priority Priority { get; init; }
                public System.DateTimeOffset CreatedAt { get; init; }
                public System.DateOnly Due { get; init; }
                public bool Rush { get; init; }
                public long Number { get; init; }
                [SqlColumn("total_cents")] public int TotalCents { get; init; }
                public string? Note { get; init; }
                public System.DateTimeOffset? ShippedAt { get; init; }
                [SqlJson] public Meta? Meta { get; init; }
                public byte[] Signature { get; init; } = [];
                public System.TimeSpan Window { get; init; }
                [SqlEmbedded] public required Money Price { get; init; }
            }

            [SqlRecord("customers")]
            public sealed partial record Customer {
                [SqlKey] public required System.Guid Id { get; init; }
                public required string Name { get; init; }
            }

            [SqlRecord]
            public sealed partial record Totals {
                public string? Label { get; init; }
            }
        }
        """;

    private const string NpgsqlAssemblyAttribute =
        "[assembly: Elarion.Sql.UseElarionSql(Provider = Elarion.Sql.SqlProvider.Npgsql)]";

    [Fact]
    public void Record_GetsASortColumnPerNonNullableComparableColumn_WithTheValueItStores() {
        var result = Generate(Records);

        NoErrors(result);
        var record = GetGenerated(result, "Sample_Domain_Order.SqlRecord.g.cs");
        var sortBy = Between(record, "public static class SortBy {", "\n    }");
        // A typed key sorts by what its converter stores.
        sortBy.Should().Contain(
            "public static global::Elarion.Sql.SqlSortColumn<Order> Id { get; } =\n"
            + "            global::Elarion.Sql.SqlSortColumn.Of<Order, global::System.Guid>(\"id\", static row => global::Sample.Domain.OrderId.ToProvider(row.Id));");
        sortBy.Should().Contain("SqlSortColumn.Of<Order, string>(\"customer\", static row => row.Customer);");
        // An enum stored by name sorts by the name, one stored by number by the number.
        sortBy.Should().Contain("SqlSortColumn.Of<Order, string>(\"status\", static row => ");
        sortBy.Should().Contain("SqlSortColumn.Of<Order, int>(\"priority\", static row => (int)row.Priority);");
        // An instant sorts as the UTC instant it is bound as.
        sortBy.Should().Contain(
            "SqlSortColumn.Of<Order, global::System.DateTimeOffset>(\"created_at\", static row => row.CreatedAt.ToUniversalTime());");
        sortBy.Should().Contain("SqlSortColumn.Of<Order, global::System.DateOnly>(\"due\", static row => row.Due);");
        sortBy.Should().Contain("SqlSortColumn.Of<Order, bool>(\"rush\", static row => row.Rush);");
        sortBy.Should().Contain("SqlSortColumn.Of<Order, long>(\"number\", static row => row.Number);");
        sortBy.Should().Contain("public static global::Elarion.Sql.SqlSortColumn<Order> TotalCents { get; } =");
        sortBy.Should().Contain("SqlSortColumn.Of<Order, int>(\"total_cents\", static row => row.TotalCents);");
        // A column of a flattened value object sorts too.
        sortBy.Should().Contain("SqlSortColumn.Of<Order, decimal>(\"price_amount\", static row => row.Price.Amount);");
        // Nullable, JSON, array, binary and interval columns get none.
        sortBy.Should().NotContain(" Note {").And.NotContain(" ShippedAt {").And.NotContain(" Meta {")
            .And.NotContain(" Signature {").And.NotContain(" Window {");
    }

    [Fact]
    public void RecordWithoutASortableColumn_GetsNoSortBy() {
        var result = Generate(Records);

        GetGenerated(result, "Sample_Domain_Totals.SqlRecord.g.cs").Should().NotContain("SortBy");
    }

    [Fact]
    public void ColumnWithADeclaredDatabaseTypeOrAnArray_GetsNoSortColumn() {
        var result = Generate(
            """
            #nullable enable
            namespace Sample.Domain {
                using Elarion.Sql;

                [SqlRecord("people")]
                public sealed partial record Person {
                    [SqlKey] public required System.Guid Id { get; init; }
                    [SqlColumn(TypeName = "citext")] public required string Email { get; init; }
                    public string[] Tags { get; init; } = [];
                }
            }
            """, NpgsqlAssemblyAttribute);

        NoErrors(result);
        var record = GetGenerated(result, "Sample_Domain_Person.SqlRecord.g.cs");
        record.Should().Contain("SqlSortColumn<Person> Id {").And.NotContain("SqlSortColumn<Person> Email {")
            .And.NotContain("SqlSortColumn<Person> Tags {");
    }

    [Fact]
    public void ReservedSortByMemberName_ReportsElsql011() {
        var result = Generate(
            """
            namespace Sample.Domain {
                [Elarion.Sql.SqlRecord]
                public sealed partial record Row {
                    public int Id { get; init; }
                    public string SortBy { get; init; } = "";
                }
            }
            """);

        result.Diagnostics.Should().ContainSingle(d => d.Id == "ELSQL011")
            .Which.GetMessage().Should().Contain("SortBy");
    }

    [Fact]
    public void SortMap_OverTheRecordsColumns_Builds() {
        CompileErrors(
                Records,
                """
                SqlSortMap<Order>.CreateBuilder("createdAt", Order.SortBy.CreatedAt, SortDirection.Descending)
                    .ThenBy(Order.SortBy.Id, SortDirection.Descending)
                    .Add("customer", Order.SortBy.Customer).ThenBy(Order.SortBy.Id)
                    .Build();
                """)
            .Should().BeEmpty();
    }

    [Theory]
    // A column of another record.
    [InlineData("SqlSortMap<Order>.CreateBuilder(\"name\", Customer.SortBy.Name).Build();")]
    // A nullable column has no sort column.
    [InlineData("SqlSortMap<Order>.CreateBuilder(\"note\", Order.SortBy.Note).Build();")]
    // Text is not a column.
    [InlineData("SqlSortMap<Order>.CreateBuilder(\"name\", \"customer\").Build();")]
    public void SortMap_OverAnythingButTheRecordsColumns_DoesNotBuild(string statement) {
        var errors = CompileErrors(Records, statement);

        errors.Should().NotBeEmpty();
        errors.Should().AllSatisfy(error => error.Location.SourceTree!.ToString().Should().Contain("namespace Sample.App"));
    }

    [Fact]
    public void IrrelevantEditReusesTrackedOutputs() {
        GeneratorCacheAssert.ReusesOutputsAfterIrrelevantEdit(
            new SqlRecordMapperGenerator(), Records, "SqlRecords", "SqlMapperRegistration");
    }

    private static GeneratorDriverRunResult Generate(string source, string? assemblyAttribute = null) {
        GeneratorDriver driver = CSharpGeneratorDriver.Create(
            [new SqlRecordMapperGenerator().AsSourceGenerator()], parseOptions: ParseOptions);
        return driver.RunGenerators(CreateCompilation(source, null, assemblyAttribute)).GetRunResult();
    }

    private static IReadOnlyList<Diagnostic> CompileErrors(string source, string statement) {
        var usage =
            $$"""
              #nullable enable
              namespace Sample.App {
                  using Elarion.Paging;
                  using Elarion.Sql;
                  using Sample.Domain;

                  public static class Sorts {
                      public static void Build() {
                          {{statement}}
                      }
                  }
              }
              """;
        GeneratorDriver driver = CSharpGeneratorDriver.Create(
            [new SqlRecordMapperGenerator().AsSourceGenerator()], parseOptions: ParseOptions);
        driver.RunGeneratorsAndUpdateCompilation(
            CreateCompilation(source, usage, null), out var output, out var generatorDiagnostics);
        generatorDiagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).Should().BeEmpty();

        return [.. output.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error)];
    }

    private static CSharpCompilation CreateCompilation(string source, string? usage, string? assemblyAttribute) {
        var trees = new List<SyntaxTree> { CSharpSyntaxTree.ParseText(source, ParseOptions) };
        if (usage is not null) trees.Add(CSharpSyntaxTree.ParseText(usage, ParseOptions));
        if (assemblyAttribute is not null) trees.Add(CSharpSyntaxTree.ParseText(assemblyAttribute, ParseOptions));

        return CSharpCompilation.Create(
            "SqlSortColumnsGeneratorTests",
            trees,
            CreateMetadataReferences(),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));
    }

    private static readonly CSharpParseOptions ParseOptions = new(LanguageVersion.Preview);

    private static void NoErrors(GeneratorDriverRunResult result) {
        result.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).Should().BeEmpty();
    }

    private static string GetGenerated(GeneratorDriverRunResult result, string fileName) {
        return result.GeneratedTrees
            .Single(tree => string.Equals(Path.GetFileName(tree.FilePath), fileName, StringComparison.Ordinal))
            .GetText()
            .ToString();
    }

    private static string Between(string text, string start, string end) {
        var from = text.IndexOf(start, StringComparison.Ordinal);
        from.Should().BeGreaterThanOrEqualTo(0);
        var to = text.IndexOf(end, from, StringComparison.Ordinal);
        return text[from..to];
    }

    private static IReadOnlyList<MetadataReference> CreateMetadataReferences() {
        var trustedPlatformAssemblies = (string?)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES");
        trustedPlatformAssemblies.Should().NotBeNull();

        return [
            .. trustedPlatformAssemblies!
                .Split(Path.PathSeparator)
                .Select(path => SharedMetadataReferences.FromFile(path)),
            SharedMetadataReferences.FromFile(typeof(Sql.SqlRecordAttribute).Assembly.Location),
            SharedMetadataReferences.FromFile(typeof(global::Elarion.Paging.SortKeySet).Assembly.Location),
            SharedMetadataReferences.FromFile(typeof(Elarion.Abstractions.AppError).Assembly.Location),
            SharedMetadataReferences.FromFile(typeof(Npgsql.NpgsqlParameter).Assembly.Location),
            SharedMetadataReferences.FromFile(typeof(Microsoft.Extensions.DependencyInjection.IServiceCollection)
                .Assembly.Location),
            SharedMetadataReferences.FromFile(
                typeof(Microsoft.Extensions.DependencyInjection.Extensions.ServiceCollectionDescriptorExtensions)
                    .Assembly.Location)
        ];
    }
}
