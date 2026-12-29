using AwesomeAssertions;
using Elarion.Sql.Generators;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Xunit;

namespace Elarion.Tests.Generators;

/// <summary>
/// The generated code of the mapped types of spec 0017 (enums, converters, flattened value objects, arrays and the
/// provider types) and the diagnostics that refuse the mappings it cannot generate.
/// </summary>
public sealed class SqlMappedTypesGeneratorTests {
    private const string NpgsqlAssemblyAttribute =
        "[assembly: Elarion.Sql.UseElarionSql(Provider = Elarion.Sql.SqlProvider.Npgsql)]";

    private const string Records =
        """
        #nullable enable
        [assembly: Elarion.Sql.SqlConverter(typeof(Sample.Domain.CustomerCodeConverter))]

        namespace Sample.Domain {
            using Elarion.Sql;

            public enum Status { Open, Closed, Shut = Closed }

            [System.Flags] public enum Marks { None = 0, Gift = 1, Express = 2 }

            [SqlEnum(SqlEnumStorage.Number)] public enum Priority { Low = 1, High = 2 }

            [SqlEnum(SqlEnumStorage.Text)] public enum Channel { Web, Phone }

            public readonly record struct OrderId(System.Guid Value) : ISqlConverter<OrderId, System.Guid> {
                public static System.Guid ToProvider(OrderId value) => value.Value;
                public static OrderId FromProvider(System.Guid value) => new(value);
            }

            public sealed record CustomerCode(string Value);

            public sealed class CustomerCodeConverter : ISqlConverter<CustomerCode, string> {
                public static string ToProvider(CustomerCode value) => value.Value;
                public static CustomerCode FromProvider(string value) => new(value);
            }

            public sealed class CentsConverter : ISqlConverter<decimal, long> {
                public static long ToProvider(decimal value) => (long)(value * 100);
                public static decimal FromProvider(long value) => value / 100m;
            }

            public readonly record struct Money(decimal Amount, string Currency);

            public sealed record Address {
                public required string Street { get; init; }
                [SqlColumn("postcode")] public string? Zip { get; init; }
            }

            [SqlRecord("orders")]
            public sealed partial record Order {
                [SqlKey] public required OrderId Id { get; init; }
                public required CustomerCode Customer { get; init; }
                public Status Status { get; init; }
                public Status? Previous { get; init; }
                public Marks Marks { get; init; }
                public Priority Priority { get; init; }
                [SqlEnum(SqlEnumStorage.Text)] public Priority Escalation { get; init; }
                [SqlConverter(typeof(CentsConverter))] public decimal Fee { get; init; }
                [SqlEmbedded] public required Money Total { get; init; }
                [SqlEmbedded(Prefix = "ship_")] public Address? ShipTo { get; init; }
                public System.DateOnly DueOn { get; init; }
                public System.TimeOnly? CutOff { get; init; }
                public System.DateTimeOffset PlacedAt { get; init; }
                [SqlVersion] public int Version { get; init; }
            }

            [SqlRecord("postgres_rows")]
            public sealed partial record PostgresRow {
                [SqlKey] public required OrderId Id { get; init; }
                public required string[] Tags { get; init; }
                public System.Collections.Generic.List<int>? Scores { get; init; }
                public System.Collections.Generic.IReadOnlyList<Status> Statuses { get; init; } = [];
                public OrderId[]? Related { get; init; }
                [SqlColumn(TypeName = "mood")] public Status Mood { get; init; }
                [SqlColumn(TypeName = "citext")] public string? Email { get; init; }
                public System.Net.IPAddress? Address { get; init; }
                public NpgsqlTypes.NpgsqlRange<int> Seats { get; init; }
            }
        }
        """;

    private const string Usage =
        """
        #nullable enable
        namespace Sample.App {
            using Elarion.Sql;
            using Sample.Domain;

            public static class Calls {
                public static async System.Threading.Tasks.Task Run(ISqlSession sql, Order order, System.Threading.CancellationToken ct) {
                    await sql.FindAsync(Order.ByKey(order.Id), ct);
                    await sql.UpdateAsync(Order.ByKey(order.Id), Order.Set.Total(new Money(1m, "EUR")), Order.Set.ShipTo(null),
                        Order.Set.Status(Status.Closed), Order.Set.Fee(2m), Order.Set.Customer(new CustomerCode("c")));
                    await sql.UpdateAsync(PostgresRow.ByKey(order.Id), PostgresRow.Set.Tags(["a"]), PostgresRow.Set.Related(null),
                        PostgresRow.Set.Statuses([Status.Open]), PostgresRow.Set.Mood(Status.Open));
                    await sql.QueryAsync<Order>($"SELECT * FROM orders WHERE id = {order.Id} AND status IN {new[] { Status.Open }}", ct);
                }
            }
        }
        """;

    // ---- Generated code ----------------------------------------------------------------------------------

    // Without their dots and underscores these names read alike, and each needs a method of its own that reads its text.
    [Fact]
    public void EnumsWhoseNamesReadAlike_AreReadApart() {
        const string source =
            """
            #nullable enable
            namespace Sample.A_B { public enum Kind { One } }
            namespace Sample.A { public enum B_Kind { One } }

            namespace Sample.A.B {
                using Elarion.Sql;

                public static class Unit { public enum Kind { One } }
                public enum UnitKind { One }
                public enum Kind { One }

                [SqlRecord("units")]
                public sealed partial record UnitRow {
                    [SqlKey] public required int Id { get; init; }
                    public Unit.Kind Nested { get; init; }
                    public UnitKind Flat { get; init; }
                    public Kind Plain { get; init; }
                    public Sample.A_B.Kind Underscored { get; init; }
                    public Sample.A.B_Kind Named { get; init; }
                }
            }
            """;

        CompileErrors(source, null, NpgsqlAssemblyAttribute).Should().BeEmpty();
    }

    // The names of generated files allow no '@', and one name for two records stops the whole generator.
    [Fact]
    public void RecordsWhoseNamespacesAreEscapedOrReadAlike_AreGenerated() {
        const string source =
            """
            #nullable enable
            namespace Sample.@event {
                [Elarion.Sql.SqlRecord("entries")]
                public sealed partial record Entry { [Elarion.Sql.SqlKey] public required int Id { get; init; } }
            }

            namespace Sample.A_B {
                [Elarion.Sql.SqlRecord("one")]
                public sealed partial record Row { [Elarion.Sql.SqlKey] public required int Id { get; init; } }
            }

            namespace Sample.A {
                [Elarion.Sql.SqlRecord("two")]
                public sealed partial record B_Row { [Elarion.Sql.SqlKey] public required int Id { get; init; } }
            }
            """;
        const string usage =
            """
            public static class Usage {
                public static object[] Texts() => [Sample.@event.Entry.Select, Sample.A_B.Row.Select, Sample.A.B_Row.Select];
            }
            """;

        CompileErrors(source, usage, NpgsqlAssemblyAttribute).Should().BeEmpty();
    }

    [Fact]
    public void ConvertedValues_ReadAndBindThroughTheirConverter() {
        var mapper = GetGenerated(Generate(Records, NpgsqlAssemblyAttribute), "Sample_Domain_Order.SqlMapper.g.cs");

        mapper.Should().Contain(
            "Id = global::Sample.Domain.OrderId.FromProvider(reader.GetFieldValue<global::System.Guid>(ordinals.Id))");
        mapper.Should().Contain(
            "Customer = global::Sample.Domain.CustomerCodeConverter.FromProvider(reader.GetFieldValue<string>(ordinals.Customer))");
        mapper.Should().Contain(
            "Fee = global::Sample.Domain.CentsConverter.FromProvider(reader.GetFieldValue<long>(ordinals.Fee))");
        mapper.Should().Contain("parameter.Value = global::Sample.Domain.OrderId.ToProvider(row.Id);");
        mapper.Should().Contain("parameter.Value = global::Sample.Domain.CentsConverter.ToProvider(row.Fee);");
        mapper.Should().Contain("parameter.Value = row.PlacedAt.ToUniversalTime();");
    }

    // Spec 0056, FR-012: a protected value maps through the framework's converter, as if the assembly declared it, and
    // registers for interpolated statements.
    [Fact]
    public void AProtectedValue_ReadsAndBindsItsStoredText() {
        var result = Generate(Row("""
                                  public Elarion.Abstractions.Protection.ProtectedValue Token { get; init; } = null!;
                                  public Elarion.Abstractions.Protection.ProtectedValue? Secret { get; init; }
                                  """));
        var mapper = GetGenerated(result, "Sample_Domain_Row.SqlMapper.g.cs");

        mapper.Should().Contain(
            "Token = global::Elarion.Sql.ProtectedValueSqlConverter.FromProvider(reader.GetFieldValue<string>(ordinals.Token))");
        mapper.Should().Contain("global::Elarion.Sql.ProtectedValueSqlConverter.ToProvider(row.Token)");
        mapper.Should().Contain("global::Elarion.Sql.ProtectedValueSqlConverter.ToProvider(row.Secret)");
        string.Concat(result.GeneratedTrees.Select(static tree => tree.GetText().ToString()))
            .Should().Contain("Register<global::Elarion.Abstractions.Protection.ProtectedValue>");
    }

    [Fact]
    public void Enums_AreStoredByTheirPropertysTypesOrAssemblysRule() {
        var mapper = GetGenerated(Generate(Records, NpgsqlAssemblyAttribute), "Sample_Domain_Order.SqlMapper.g.cs");
        const string values = "global::Elarion.Sql.Generated.SqlMappedTypesGeneratorTestsSqlValues";

        // Text by default, a [Flags] enum and an enum that declares it as its number, a property's override as text.
        mapper.Should().Contain($"Status = {values}.Sample_Domain_StatusFromText(reader.GetFieldValue<string>(ordinals.Status))");
        mapper.Should().Contain("Marks = (global::Sample.Domain.Marks)reader.GetFieldValue<int>(ordinals.Marks)");
        mapper.Should().Contain("Priority = (global::Sample.Domain.Priority)reader.GetFieldValue<int>(ordinals.Priority)");
        mapper.Should().Contain(
            $"Escalation = {values}.Sample_Domain_PriorityFromText(reader.GetFieldValue<string>(ordinals.Escalation))");
        mapper.Should().Contain($"parameter.Value = {values}.ToText(row.Status);");
        mapper.Should().Contain("parameter.Value = (int)row.Marks;");
    }

    [Fact]
    public void AssemblyEnumStorageNumber_StoresUndeclaredEnumsAsNumbers_AndLeavesDeclaredOnesAlone() {
        var result = Generate(
            Records,
            "[assembly: Elarion.Sql.UseElarionSql(Provider = Elarion.Sql.SqlProvider.Npgsql, EnumStorage = Elarion.Sql.SqlEnumStorage.Number)]");
        var mapper = GetGenerated(result, "Sample_Domain_Order.SqlMapper.g.cs");
        var values = GetGenerated(result, "ElarionSqlValues.g.cs");

        mapper.Should().Contain("Status = (global::Sample.Domain.Status)reader.GetFieldValue<int>(ordinals.Status)");
        mapper.Should().Contain("parameter.Value = (int)row.Status;");
        values.Should().Contain("RegisterValue<global::Sample.Domain.Status>(static value => (int)value");
        // The enum that declares text, and the property that does, keep it.
        values.Should().Contain("RegisterValue<global::Sample.Domain.Channel>(static value => ToText(value)");
        mapper.Should().Contain(
            "Escalation = global::Elarion.Sql.Generated.SqlMappedTypesGeneratorTestsSqlValues.Sample_Domain_PriorityFromText(");
    }

    [Fact]
    public void ValuesClass_RegistersEveryTypeRule_AndNamesEveryTextEnum() {
        var source = GetGenerated(Generate(Records, NpgsqlAssemblyAttribute), "ElarionSqlValues.g.cs");

        source.Should().Contain("internal static class SqlMappedTypesGeneratorTestsSqlValues");
        source.Should().Contain("[global::System.Runtime.CompilerServices.ModuleInitializer]");
        source.Should().Contain(
            "RegisterValue<global::Sample.Domain.OrderId>(static value => global::Sample.Domain.OrderId.ToProvider(value)");
        source.Should().Contain(
            "Register<global::Sample.Domain.CustomerCode>(static value => global::Sample.Domain.CustomerCodeConverter.ToProvider(value)");
        source.Should().Contain("RegisterValue<global::Sample.Domain.Status>(static value => ToText(value)");
        source.Should().Contain("RegisterValue<global::Sample.Domain.Marks>(static value => (int)value");
        // The type's rule, not the one property's override.
        source.Should().Contain("RegisterValue<global::Sample.Domain.Priority>(static value => (int)value");
        // An enum no record maps registers by its own [SqlEnum].
        source.Should().Contain("RegisterValue<global::Sample.Domain.Channel>(static value => ToText(value)");
        // A converter a property declares changes that column only.
        source.Should().NotContain("Register<decimal>").And.NotContain("RegisterValue<decimal>");
        // An alias is read, and the first name of its value written.
        source.Should().Contain("\"Shut\" => global::Sample.Domain.Status.Shut,");
        source.Should().NotContain("global::Sample.Domain.Status.Shut => \"Shut\"");
        source.Should().Contain("global::Sample.Domain.Status.Closed => \"Closed\",");
    }

    [Fact]
    public void ValuesClass_RegistersTheReadARecordMakesOfEachType() {
        // Spec 0048, FR-003: a single value of the type reads as a record's column of the type does.
        var source = GetGenerated(Generate(Records, NpgsqlAssemblyAttribute), "ElarionSqlValues.g.cs");

        source.Should().Contain(
            "static (reader, ordinal) => global::Sample.Domain.OrderId.FromProvider(reader.GetFieldValue<global::System.Guid>(ordinal))");
        source.Should().Contain(
            "static (reader, ordinal) => global::Sample.Domain.CustomerCodeConverter.FromProvider(reader.GetFieldValue<string>(ordinal))");
        source.Should().Contain(
            "static (reader, ordinal) => Sample_Domain_StatusFromText(reader.GetFieldValue<string>(ordinal))");
        source.Should().Contain(
            "static (reader, ordinal) => (global::Sample.Domain.Priority)reader.GetFieldValue<int>(ordinal)");
        // A reference type registers with Register, a value type with RegisterValue, which also reads its nullable form.
        source.Should().Contain("SqlValueConversions.Register<global::Sample.Domain.CustomerCode>(");
        source.Should().Contain("SqlValueConversions.RegisterValue<global::Sample.Domain.OrderId>(");
    }

    [Fact]
    public void FlattenedValueObjects_MapAColumnPerMember_AndAssignThemTogether() {
        var result = Generate(Records, NpgsqlAssemblyAttribute);
        var mapper = GetGenerated(result, "Sample_Domain_Order.SqlMapper.g.cs");
        var record = GetGenerated(result, "Sample_Domain_Order.SqlRecord.g.cs");

        mapper.Should().Contain("public const string TotalAmount = \"total_amount\";");
        mapper.Should().Contain("public const string ShipToZip = \"ship_postcode\";");
        mapper.Should().Contain("var __Total = new global::Sample.Domain.Money { Amount = __TotalAmount, Currency = __TotalCurrency };");
        // A nullable value object is null when every one of its columns is.
        mapper.Should().Contain(
            "var __ShipTo = reader.IsDBNull(ordinals.ShipToStreet) && reader.IsDBNull(ordinals.ShipToZip) ? null :");
        mapper.Should().Contain(
            "parameter.Value = row.ShipTo is null ? (object)global::System.DBNull.Value : row.ShipTo!.Street;");
        record.Should().Contain(
            "public static global::Elarion.Sql.SqlAssignment<Order> Total(global::Sample.Domain.Money value) =>");
        record.Should().Contain(
            "global::Elarion.Sql.SqlAssignment<Order>.OfColumns(7, new object?[] { value.Amount, value.Currency });");
    }

    [Fact]
    public void PostgreSqlTypes_ReadTheirShape_AndBindTheirDataTypeName() {
        var mapper = GetGenerated(Generate(Records, NpgsqlAssemblyAttribute), "Sample_Domain_PostgresRow.SqlMapper.g.cs");

        mapper.Should().Contain("Tags = reader.GetFieldValue<string[]>(ordinals.Tags)");
        mapper.Should().Contain(
            "Scores = reader.IsDBNull(ordinals.Scores) ? null : reader.GetFieldValue<global::System.Collections.Generic.List<int>>(ordinals.Scores)");
        mapper.Should().Contain(
            "Statuses = global::System.Array.ConvertAll(reader.GetFieldValue<string[]>(ordinals.Statuses), static element => global::Elarion.Sql.Generated.SqlMappedTypesGeneratorTestsSqlValues.Sample_Domain_StatusFromText(element))");
        mapper.Should().Contain(
            "global::System.Linq.Enumerable.ToArray(global::System.Linq.Enumerable.Select(row.Statuses, static element => global::Elarion.Sql.Generated.SqlMappedTypesGeneratorTestsSqlValues.ToText(element)))");
        mapper.Should().Contain(
            "global::System.Array.ConvertAll(reader.GetFieldValue<global::System.Guid[]>(ordinals.Related), static element => global::Sample.Domain.OrderId.FromProvider(element))");
        mapper.Should().MatchRegex(@"(npgsql\d+)\.DataTypeName = ""mood"";");
        mapper.Should().MatchRegex(@"(npgsql\d+)\.DataTypeName = ""citext"";");
        mapper.Should().Contain("Address = reader.IsDBNull(ordinals.Address) ? null : reader.GetFieldValue<global::System.Net.IPAddress>(ordinals.Address)");
        mapper.Should().Contain("Seats = reader.GetFieldValue<global::NpgsqlTypes.NpgsqlRange<int>>(ordinals.Seats)");
    }

    [Fact]
    public void GeneratedSource_CompilesAndEveryStatementCanBeCalled() {
        CompileErrors(Records, Usage, NpgsqlAssemblyAttribute).Should().BeEmpty();
    }

    [Fact]
    public void IrrelevantEditReusesTrackedOutputs() {
        GeneratorCacheAssert.ReusesOutputsAfterIrrelevantEdit(
            new SqlRecordMapperGenerator(), Records, "SqlRecords", "SqlMapperRegistration", "SqlAssemblyConverters",
            "SqlDeclaredEnums");
    }

    // ---- Diagnostics -------------------------------------------------------------------------------------

    [Theory]
    // An assembly converter for a built-in column type would change every column and statement.
    [InlineData("[assembly: Elarion.Sql.SqlConverter(typeof(Sample.Domain.IntText))]", "public int Count { get; init; }", "built-in column type")]
    // A converter whose column type is not one.
    [InlineData("", "[SqlConverter(typeof(UriConverter))] public System.Uri? Link { get; init; }", "is not a supported SQL column type")]
    // A converter declared on a property of another type.
    [InlineData("", "[SqlConverter(typeof(IntText))] public long Count { get; init; }", "does not implement ISqlConverter<long, TProvider>")]
    // A type that is no converter.
    [InlineData("[assembly: Elarion.Sql.SqlConverter(typeof(Sample.Domain.Row))]", "public int Count { get; init; }", "does not implement ISqlConverter")]
    // Two converters the assembly declares for one type.
    [InlineData("[assembly: Elarion.Sql.SqlConverter(typeof(Sample.Domain.WrapText))] [assembly: Elarion.Sql.SqlConverter(typeof(Sample.Domain.WrapNumber))]",
        "public Wrap? Value { get; init; }", "two converters")]
    public void InvalidConverter_ReportsElsql016(string assemblyAttribute, string member, string reason) {
        var diagnostic = SingleError(Row(member), assemblyAttribute);

        diagnostic.Id.Should().Be("ELSQL016");
        diagnostic.GetMessage().Should().Contain(reason);
    }

    [Theory]
    [InlineData("public string[] Tags { get; init; } = [];", "is an array")]
    [InlineData("public System.Net.IPAddress? Address { get; init; }", "System.Net.IPAddress")]
    [InlineData("public NpgsqlTypes.NpgsqlRange<int> Seats { get; init; }", "NpgsqlRange<int>")]
    [InlineData("[SqlColumn(TypeName = \"citext\")] public string Email { get; init; } = \"\";", "'citext'")]
    public void PostgreSqlOnlyColumn_WithoutTheNpgsqlProvider_ReportsElsql017(string member, string reason) {
        var diagnostic = SingleError(Row(member));

        diagnostic.Id.Should().Be("ELSQL017");
        diagnostic.GetMessage().Should().Contain(reason);
    }

    // Spec 0166, FR-023: pgvector's types are read and written as float[] and as nothing else.
    [Theory]
    [InlineData("[SqlColumn(TypeName = \"vector\")] public string Embedding { get; init; } = \"\";", "string")]
    [InlineData("[SqlColumn(TypeName = \"halfvec\")] public System.Collections.Generic.List<float>? Embedding { get; init; }", "List<float>")]
    [InlineData("[SqlColumn(TypeName = \"vector\")] public double[]? Embedding { get; init; }", "double[]")]
    [InlineData("[SqlColumn(TypeName = \"extensions.vector\")] public float?[]? Embedding { get; init; }", "float?[]")]
    public void AVectorOnAnotherTypeThanFloatArray_ReportsElsql081(string member, string type) {
        var diagnostic = SingleError(Row(member), NpgsqlAssemblyAttribute);

        diagnostic.Id.Should().Be("ELSQL081");
        diagnostic.GetMessage().Should().Contain(type).And.Contain("float[]");
    }

    [Fact]
    public void AVector_BindsItsDataTypeName_InStatementsAndTheCopy() {
        var mapper = GetGenerated(Generate(Row(
            "[SqlColumn(TypeName = \"vector\")] public float[]? Embedding { get; init; }"
            + " [SqlColumn(TypeName = \"halfvec\")] public float[] Half { get; init; } = [];"), NpgsqlAssemblyAttribute),
            "Sample_Domain_Row.SqlMapper.g.cs");

        mapper.Should().MatchRegex(@"(npgsql\d+)\.DataTypeName = ""vector"";");
        mapper.Should().MatchRegex(@"(npgsql\d+)\.DataTypeName = ""halfvec"";");
        mapper.Should().Contain("Half = reader.GetFieldValue<float[]>(ordinals.Half)");
        mapper.Should().Contain("await importer.WriteAsync(row.Half, \"halfvec\", cancellationToken)");
    }

    [Theory]
    [InlineData("[SqlEnum(SqlEnumStorage.Text)] public int Count { get; init; }", "not an enum")]
    [InlineData("[SqlEnum(SqlEnumStorage.Text)] public Marks Marks { get; init; }", "[Flags]")]
    public void InvalidEnumStorage_ReportsElsql018(string member, string reason) {
        var diagnostic = SingleError(Row(member));

        diagnostic.Id.Should().Be("ELSQL018");
        diagnostic.GetMessage().Should().Contain(reason);
    }

    [Fact]
    public void FlagsEnumDeclaredAsText_ReportsElsql018() {
        var diagnostic = SingleError(
            Row("public int Count { get; init; }") + """
                                                     namespace Sample.Domain {
                                                         [System.Flags, Elarion.Sql.SqlEnum(Elarion.Sql.SqlEnumStorage.Text)]
                                                         public enum Options { None = 0, A = 1 }
                                                     }
                                                     """);

        diagnostic.Id.Should().Be("ELSQL018");
        diagnostic.GetMessage().Should().Contain("Sample.Domain.Options").And.Contain("[Flags]");
    }

    [Theory]
    [InlineData("[SqlEmbedded] public string Name { get; init; } = \"\";", "not a class or struct of its own")]
    [InlineData("[SqlEmbedded] public Keyed Part { get; init; } = new();", "[SqlKey]")]
    [InlineData("[SqlEmbedded] public Nested Part { get; init; } = new();", "[SqlEmbedded]")]
    [InlineData("[SqlEmbedded, SqlVersion] public Money Part { get; init; }", "[SqlVersion]")]
    [InlineData("[SqlEmbedded] public Unbindable Part { get; init; } = null!;", "construct")]
    public void InvalidFlattenedValueObject_ReportsElsql019(string member, string reason) {
        var diagnostic = SingleError(Row(member));

        diagnostic.Id.Should().Be("ELSQL019");
        diagnostic.GetMessage().Should().Contain(reason);
    }

    [Theory]
    [InlineData("[SqlJson, SqlEmbedded] public Money Part { get; init; }")]
    [InlineData("[SqlJson, SqlConverter(typeof(IntText))] public int Count { get; init; }")]
    [InlineData("[SqlEmbedded, SqlEnum(SqlEnumStorage.Text)] public Money Part { get; init; }")]
    public void ConflictingMappingAttributes_ReportElsql020(string member) {
        SingleError(Row(member)).Id.Should().Be("ELSQL020");
    }

    [Theory]
    [InlineData("[SqlKey] public string[] Tags { get; init; } = [];", "array")]
    [InlineData("[SqlKey, SqlEmbedded] public Money Part { get; init; }", "[SqlEmbedded]")]
    [InlineData("[SqlKey, SqlJson] public Money Part { get; init; }", "JSON")]
    [InlineData("[SqlKey] public Elarion.Abstractions.Protection.ProtectedValue Secret { get; init; } = null!;", "protected column")]
    public void KeyOfSeveralOrStructuredValues_ReportsElsql013(string member, string reason) {
        var diagnostic = SingleError(KeyedRow(member), NpgsqlAssemblyAttribute);

        diagnostic.Id.Should().Be("ELSQL013");
        diagnostic.GetMessage().Should().Contain(reason);
    }

    [Theory]
    [InlineData("public int?[] Scores { get; init; } = [];")]
    [InlineData("public System.Collections.Generic.List<byte[]> Blobs { get; init; } = [];")]
    [InlineData("public System.Collections.Generic.List<System.Net.IPAddress> Hosts { get; init; } = [];")]
    [InlineData("public int[][] Grid { get; init; } = [];")]
    public void UnsupportedArrayElement_ReportsElsql001(string member) {
        SingleError(Row(member), NpgsqlAssemblyAttribute).Id.Should().Be("ELSQL001");
    }

    // ---- Harness -----------------------------------------------------------------------------------------

    private const string Support =
        """
        #nullable enable
        namespace Sample.Domain {
            using Elarion.Sql;

            [System.Flags] public enum Marks { None = 0, Gift = 1 }

            public sealed class IntText : ISqlConverter<int, string> {
                public static string ToProvider(int value) => value.ToString();
                public static int FromProvider(string value) => int.Parse(value);
            }

            public sealed class UriConverter : ISqlConverter<System.Uri, System.Uri> {
                public static System.Uri ToProvider(System.Uri value) => value;
                public static System.Uri FromProvider(System.Uri value) => value;
            }

            public sealed record Wrap(string Value);

            public sealed class WrapText : ISqlConverter<Wrap, string> {
                public static string ToProvider(Wrap value) => value.Value;
                public static Wrap FromProvider(string value) => new(value);
            }

            public sealed class WrapNumber : ISqlConverter<Wrap, int> {
                public static int ToProvider(Wrap value) => value.Value.Length;
                public static Wrap FromProvider(int value) => new(new string('x', value));
            }

            public readonly record struct Money(decimal Amount, string Currency);

            public sealed class Keyed { [SqlKey] public int Id { get; init; } }

            public sealed class Nested { [SqlEmbedded] public Money Inner { get; init; } }

            public sealed class Unbindable {
                public Unbindable(int other) { }
                public string Name { get; init; } = "";
            }
        }
        """;

    private static string Row(string member) {
        return Support + $$"""

                           namespace Sample.Domain {
                               using Elarion.Sql;

                               [SqlRecord("rows")]
                               public sealed partial record Row {
                                   public System.Guid Id { get; init; }
                                   {{member}}
                               }
                           }
                           """;
    }

    private static string KeyedRow(string member) {
        return Support + $$"""

                           namespace Sample.Domain {
                               using Elarion.Sql;

                               [SqlRecord("rows")]
                               public sealed partial record Row {
                                   {{member}}
                                   public string Name { get; init; } = "";
                               }
                           }
                           """;
    }

    private static Diagnostic SingleError(string source, string? assemblyAttribute = null) {
        var result = Generate(source, assemblyAttribute);
        return result.Diagnostics.Should().ContainSingle(d => d.Severity == DiagnosticSeverity.Error).Which;
    }

    private static GeneratorDriverRunResult Generate(string source, string? assemblyAttribute = null) {
        GeneratorDriver driver = CSharpGeneratorDriver.Create(
            [new SqlRecordMapperGenerator().AsSourceGenerator()], parseOptions: ParseOptions);
        return driver.RunGenerators(CreateCompilation(source, null, assemblyAttribute)).GetRunResult();
    }

    private static IReadOnlyList<Diagnostic> CompileErrors(string source, string? usage, string? assemblyAttribute) {
        GeneratorDriver driver = CSharpGeneratorDriver.Create(
            [new SqlRecordMapperGenerator().AsSourceGenerator()], parseOptions: ParseOptions);
        driver.RunGeneratorsAndUpdateCompilation(
            CreateCompilation(source, usage, assemblyAttribute), out var output, out var generatorDiagnostics);
        generatorDiagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).Should().BeEmpty();

        return [.. output.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error)];
    }

    private static CSharpCompilation CreateCompilation(string source, string? usage, string? assemblyAttribute) {
        var trees = new List<SyntaxTree> { CSharpSyntaxTree.ParseText(source, ParseOptions) };
        if (usage is not null) trees.Add(CSharpSyntaxTree.ParseText(usage, ParseOptions));
        if (!string.IsNullOrEmpty(assemblyAttribute))
            trees.Add(CSharpSyntaxTree.ParseText(assemblyAttribute, ParseOptions));

        return CSharpCompilation.Create(
            "SqlMappedTypesGeneratorTests",
            trees,
            CreateMetadataReferences(),
            new CSharpCompilationOptions(
                OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));
    }

    private static readonly CSharpParseOptions ParseOptions = new(LanguageVersion.Preview);

    private static string GetGenerated(GeneratorDriverRunResult result, string fileName) {
        result.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).Should().BeEmpty();
        return result.GeneratedTrees
            .Single(tree => string.Equals(Path.GetFileName(tree.FilePath), fileName, StringComparison.Ordinal))
            .GetText()
            .ToString();
    }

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
}
