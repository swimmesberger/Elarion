using AwesomeAssertions;
using Elarion.Migrations;
using Elarion.Sql.Generators;
using Microsoft.CodeAnalysis;
using Xunit;

namespace Elarion.Tests.Generators;

/// <summary>
/// Array parameters of declared queries in the generator (spec 0102): the collections taken, how their elements bind, the
/// type of a null, ELSQL070 for what no array holds, ELSQL078 for an array in an <c>IN</c> list, and the statement
/// registered and checked like any fixed text.
/// </summary>
public sealed partial class SqlDeclaredQueryGeneratorTests {
    private const string NpgsqlProvider = "[assembly: Elarion.Sql.UseElarionSql(Provider = Elarion.Sql.SqlProvider.Npgsql)]";

    [Theory]
    [InlineData("string[]")]
    [InlineData("List<string>")]
    [InlineData("IReadOnlyList<string>")]
    [InlineData("IReadOnlyCollection<string>")]
    public void ACollection_BindsAsOneArray_UnderItsPlaceholder(string type) {
        var (errors, generated) = Compile(Handler(
            $$"""
              [SqlQuery("SELECT device_id, name, notes FROM devices WHERE device_id = ANY(@ids) AND name <> @name")]
              private static partial Task<List<Device>> QueryAsync(ISqlStatementSession db, {{type}} ids, string name);
              """), Snapshot());

        errors.Should().BeEmpty();
        generated.Should().Contain("WHERE device_id = ANY($1) AND name <> $2\";")
            .And.Contain("__parameter.Value = global::Elarion.Sql.SqlDeclaredQueries.ArrayValue<string>(ids ?? throw new global::System.ArgumentNullException(\"ids\"));")
            .And.Contain("RequireArrayParameters(__connection, \"ListDevices.QueryAsync\", \"ids\");");
        generated.Split("CreateParameter()").Should().HaveCount(3);
        // The provider is refused before the connection is opened.
        generated.IndexOf("RequireArrayParameters(", StringComparison.Ordinal).Should()
            .BeLessThan(generated.IndexOf("OpenAsync(", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("int[]", "ArrayValue<int>(values ?? ")]
    [InlineData("int?[]", "ArrayValue<int?>(values ?? ")]
    [InlineData("string?[]", "ArrayValue<string?>(values ?? ")]
    [InlineData("byte[][]", "ArrayValue<byte[]>(values ?? ")]
    [InlineData("DateTimeOffset[]", "static __element => __element.ToUniversalTime())")]
    [InlineData("DateTimeOffset?[]", "static __element => __element is null ? (global::System.DateTimeOffset?)null : __element.Value.ToUniversalTime())")]
    [InlineData("DeviceKind[]", "static __element => global::Elarion.Sql.Generated.SqlDeclaredQueryGeneratorTestsSqlValues.ToText(__element))")]
    [InlineData("DeviceKind?[]", "static __element => __element is null ? (string?)null : global::Elarion.Sql.Generated.SqlDeclaredQueryGeneratorTestsSqlValues.ToText(__element.Value))")]
    [InlineData("DeviceRank[]", "static __element => (int)__element)")]
    [InlineData("DeviceRef[]", "static __element => global::Sample.Domain.DeviceRef.ToProvider(__element))")]
    [InlineData("IReadOnlyList<DeviceRef?>", "static __element => __element is null ? (global::System.Guid?)null : global::Sample.Domain.DeviceRef.ToProvider(__element.Value))")]
    [InlineData("List<DeviceCode?>", "static __element => __element is null ? (string?)null : global::Sample.Domain.DeviceCode.ToProvider(__element))")]
    public void EachElement_BindsAsAColumnOfItsTypeDoes_ANullElementAsNull(string type, string expected) {
        var (errors, generated) = Compile(Handler(
            $$"""
              [SqlQuery("SELECT cardinality(@values)")]
              private static partial Task<int> CountAsync(ISqlStatementSession db, {{type}} values);
              """) + ElementTypes, Snapshot());

        errors.Should().BeEmpty();
        generated.Should().Contain(expected);
    }

    [Fact]
    public void AParamsArray_Compiles() {
        var (errors, _) = Compile(Handler(
            """
            [SqlQuery("SELECT cardinality(@values)")]
            private static partial Task<int> CountAsync(ISqlStatementSession db, params int[] values);
            """), Snapshot());

        errors.Should().BeEmpty();
    }

    [Theory]
    [InlineData("IEnumerable<string>", "nor an array of them")]
    [InlineData("HashSet<string>", "nor an array of them")]
    [InlineData("string[,]", "nor an array of them")]
    [InlineData("SqlArray", "take the collection itself")]
    [InlineData("string[][]", "whose elements of type 'string[]' are not values a column binds")]
    [InlineData("List<Device>", "whose elements of type 'Sample.Domain.Device' are not values a column binds")]
    [InlineData("List<byte>", "take a byte[]")]
    [InlineData("char[]", "bound as 'char'")]
    [InlineData("uint[]", "bound as 'uint'")]
    public void ACollectionNoArrayParameterHolds_IsELSQL070(string type, string expected) {
        var result = Generate(Handler(
            $$"""
              [SqlQuery("SELECT device_id, name, notes FROM devices WHERE device_id = ANY(@ids)")]
              private static partial Task<List<Device>> QueryAsync(ISqlStatementSession db, {{type}} ids);
              """), Snapshot());

        var diagnostic = result.Diagnostics.Should().ContainSingle().Which;
        diagnostic.Id.Should().Be("ELSQL070");
        diagnostic.GetMessage().Should().Contain("takes 'ids'").And.Contain(expected);
    }

    [Fact]
    public void AByteArray_StaysOneBinaryValue() {
        var (errors, generated) = Compile(Handler(
            """
            [SqlQuery("SELECT device_id, name, notes FROM devices WHERE sha256(name::bytea) = @hash")]
            private static partial Task<List<Device>> QueryAsync(ISqlStatementSession db, byte[] hash);
            """), Snapshot());

        errors.Should().BeEmpty();
        generated.Should().Contain("__parameter.Value = hash;").And.NotContain("ArrayValue").And.NotContain("RequireArrayParameters");
    }

    [Theory]
    [InlineData("device_id IN (@ids)", "'IN' takes", "= ANY(@ids)")]
    [InlineData("device_id in ( /* all */ @ids )", "'IN' takes", "= ANY(@ids)")]
    [InlineData("device_id NOT IN (@ids)", "'NOT IN' takes", "<> ALL(@ids)")]
    [InlineData("device_id IN ('a', @ids)", "'IN' takes", "= ANY(@ids)")]
    [InlineData("device_id IN @ids", "'IN' takes", "= ANY(@ids)")]
    public void AnArrayInAnInList_IsELSQL078_NamingWhatToWrite(string where, string keyword, string expected) {
        var result = Generate(Handler(
            $$"""
              [SqlQuery("SELECT device_id, name, notes FROM devices WHERE {{where}}")]
              private static partial Task<List<Device>> QueryAsync(ISqlStatementSession db, string[] ids);
              """), Snapshot());

        var diagnostic = result.Diagnostics.Should().ContainSingle().Which;
        diagnostic.Id.Should().Be("ELSQL078");
        diagnostic.Severity.Should().Be(DiagnosticSeverity.Error);
        diagnostic.GetMessage().Should().Contain("'@ids'").And.Contain(keyword).And.Contain(expected);
    }

    [Theory]
    [InlineData("device_id IN (SELECT unnest(@ids))")]
    [InlineData("device_id IN ((@ids)[1], name)")]
    [InlineData("device_id = ANY(@ids) AND name IN ('IN (@ids)', 'b') -- IN (@ids)")]
    [InlineData("device_id = ANY(@ids::text[]) AND ARRAY[name] <@ @ids AND ARRAY[name] && @ids")]
    public void AnArrayElsewhere_IsNoELSQL078(string where) {
        var (errors, _) = Compile(Handler(
            $$"""
              [SqlQuery("SELECT device_id, name, notes FROM devices WHERE {{where}}")]
              private static partial Task<List<Device>> QueryAsync(ISqlStatementSession db, string[] ids);
              """), Snapshot());

        errors.Should().BeEmpty();
    }

    [Fact]
    public void ANullableArray_IsAnOptionalFilter_FoldedLikeAnyOther() {
        var (errors, generated) = Compile(Handler(
            """
            [SqlQuery("SELECT device_id, name, notes FROM devices WHERE (@ids IS NULL OR device_id = ANY(@ids)) AND (@name IS NULL OR name = @name)")]
            private static partial Task<List<Device>> SearchAsync(ISqlStatementSession db, IReadOnlyCollection<string>? ids, string? name);
            """), Snapshot());

        errors.Should().BeEmpty();
        generated.Should().Contain($"0 => \"{Select} WHERE (TRUE) AND (TRUE)\",")
            .And.Contain($"1 => \"{Select} WHERE (device_id = ANY($1)) AND (TRUE)\",")
            .And.Contain("object? __value0 = global::Elarion.Sql.SqlDeclaredQueries.ArrayValue<string>(ids);")
            .And.Contain("(__value0 is null or global::System.DBNull ? 0 : 1)")
            .And.Contain("RequireArrayParameters(");
    }

    [Fact]
    public void ANullArray_IsTypedUnderNpgsql_AndUntypedInAnAssemblyThatDoesNotKnowIt() {
        var source = Handler(
            """
            [SqlQuery("SELECT device_id, name, notes FROM devices WHERE (@ids IS NULL OR device_id = ANY(@ids)) AND (@kinds IS NULL OR name = ANY(@kinds)) AND @refs IS NULL AND @at IS NULL")]
            private static partial Task<List<Device>> SearchAsync(ISqlStatementSession db, string[]? ids, List<DeviceKind>? kinds, DeviceRef[]? refs, DateTime[]? at);
            """) + ElementTypes;

        var (portableErrors, portable) = Compile(source, Snapshot());
        var (errors, generated) = Compile(source.Replace("namespace Sample.Domain;", NpgsqlProvider + "\nnamespace Sample.Domain;"), Snapshot());

        portableErrors.Should().BeEmpty();
        portable.Should().NotContain("Npgsql.").And.NotContain("DbType");
        errors.Should().BeEmpty();
        generated.Should().Contain("if (__typed is null && __parameter is global::Npgsql.NpgsqlParameter __npgsql) __npgsql.NpgsqlDbType = global::NpgsqlTypes.NpgsqlDbType.Array | global::NpgsqlTypes.NpgsqlDbType.Text;")
            .And.Contain("global::NpgsqlTypes.NpgsqlDbType.Array | global::NpgsqlTypes.NpgsqlDbType.Uuid;");
        // What a DateTime binds as depends on its kind, so its null names no type.
        generated.Split("NpgsqlDbType.Array").Should().HaveCount(4);
    }

    [Fact]
    public void AQueryOfAnArray_IsRegistered_AndCheckedAgainstItsDescription() {
        const string text = "SELECT device_id, notes FROM devices WHERE device_id = ANY(@p0)";
        var handler = Handler(
            """
            [SqlQuery("SELECT device_id, notes FROM devices WHERE device_id = ANY(@ids)")]
            private static partial Task<List<Device>> SomeAsync(ISqlStatementSession db, string[] ids);
            """);
        var described = new SchemaStatement {
            Text = text,
            Parameters = ["text[]"],
            Columns = [Column("device_id", "text", false), Column("notes", "text", true)]
        };

        Catalog(Generate(handler, Snapshot())).Should().Contain(text);
        Generate(handler, Snapshot([described])).Diagnostics.Select(d => d.Id).Should().Equal("ELSQL038");
    }

    [Fact]
    public void TheArrayPipeline_IsReusedAfterAnIrrelevantEdit() {
        GeneratorCacheAssert.ReusesOutputsAfterIrrelevantEdit(
            new SqlRecordMapperGenerator(),
            Handler(
                """
                [SqlQuery("SELECT device_id, name, notes FROM devices WHERE device_id = ANY(@ids) AND (@kinds IS NULL OR name = ANY(@kinds))")]
                private static partial Task<List<Device>> SomeAsync(ISqlStatementSession db, string[] ids, IReadOnlyList<DeviceKind>? kinds);
                """),
            "SqlDeclaredQueries", "SqlDeclaredQueriesChecked", "SqlDeclaredQueryRules");
    }

    private const string ElementTypes =
        """

        [SqlEnum(SqlEnumStorage.Number)] public enum DeviceRank { Low = 1, High = 2 }

        public readonly record struct DeviceRef(Guid Value) : ISqlConverter<DeviceRef, Guid> {
            public static Guid ToProvider(DeviceRef value) => value.Value;
            public static DeviceRef FromProvider(Guid value) => new(value);
        }

        public sealed record DeviceCode(string Value) : ISqlConverter<DeviceCode, string> {
            public static string ToProvider(DeviceCode value) => value.Value;
            public static DeviceCode FromProvider(string value) => new(value);
        }
        """;
}
