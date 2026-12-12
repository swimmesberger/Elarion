using AwesomeAssertions;
using Elarion.Migrations;
using Elarion.Sql.Generators;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Xunit;

namespace Elarion.Tests.Generators;

/// <summary>
/// What a declared query answers (spec 0047): the statement's kind read from its text, a SQL record, a single value or a
/// plain row type read from rows, the rows changed as <c>int</c>, nothing; ELSQL074 to ELSQL077, and the answer checked
/// against the statement's description.
/// </summary>
public sealed partial class SqlDeclaredQueryGeneratorTests {
    // Types an application declares elsewhere, without an Elarion attribute and not partial.
    private const string RowTypes =
        """

        public sealed record DeviceSummary(string DeviceId, string? Notes);

        public sealed class DeviceLine {
            public required string DeviceId { get; init; }
            public string? DisplayName { get; set; }
            public string Computed => DeviceId;
        }

        public readonly record struct DeviceCount(string Name, long Total);

        public sealed class TwoWays {
            public TwoWays(string deviceId) { }
            public TwoWays(int count) { }
        }

        public sealed record WithList(string Name, List<int> Ids);

        public sealed record Ambiguous {
            public string? UserId { get; init; }
            public string? User_Id { get; init; }
        }

        public abstract class Base {
            public string? Name { get; set; }
        }

        public class Named {
            public string? DeviceId { get; set; }
            public string? Notes { get; set; }
        }

        public sealed class Renamed : Named {
            public new string? Notes => base.Notes;
        }

        """;

    private const string RowsChangedCall = "return await global::Elarion.Sql.SqlDeclaredQueries.ExecuteAsync(__command, default)";

    [Theory]
    [InlineData("Task<int>", "SELECT coalesce(count(*), 0)::integer FROM devices WHERE name = @id", "ReadValueAsync<int>(__command, false, default)")]
    [InlineData("ValueTask<int>", "select count(*) from devices where name = @id", "ReadValueAsync<int>(__command, false, default)")]
    [InlineData("Task<int>", "-- UPDATE devices\\n/* DELETE */ ((SELECT count(*) FROM devices WHERE name = @id))", "ReadValueAsync<int>(__command, false, default)")]
    [InlineData("Task<int>", "WITH gone AS (DELETE FROM devices WHERE name = @id RETURNING device_id) SELECT count(*) FROM gone", "ReadValueAsync<int>(__command, false, default)")]
    [InlineData("Task<int>", "WITH RECURSIVE \\\"update\\\" AS MATERIALIZED (SELECT @id AS n) SELECT count(*) FROM \\\"update\\\"", "ReadValueAsync<int>(__command, false, default)")]
    [InlineData("Task<int>", "(WITH a AS (SELECT @id AS n) SELECT count(*) FROM a)", "ReadValueAsync<int>(__command, false, default)")]
    [InlineData("Task<int>", "VALUES (length(@id))", "ReadValueAsync<int>(__command, false, default)")]
    [InlineData("Task<long?>", "TABLE devices ORDER BY @id", "ReadValueAsync<long?>(__command, true, default)")]
    [InlineData("Task<string?>", "SELECT notes FROM devices WHERE device_id = @id", "ReadValueAsync<string?>(__command, true, default)")]
    [InlineData("Task<string>", "SELECT name FROM devices WHERE device_id = @id", "ReadValueAsync<string>(__command, false, default)")]
    [InlineData("ValueTask<bool>", "SELECT EXISTS (SELECT 1 FROM devices WHERE device_id = @id)", "ReadValueAsync<bool>(__command, false, default)")]
    [InlineData("Task<Guid?>", "SELECT gen_random_uuid() WHERE @id IS NOT NULL", "ReadValueAsync<global::System.Guid?>(__command, true, default)")]
    [InlineData("Task<List<string>>", "SELECT device_id FROM devices WHERE name = @id", "ReadValuesAsync<string>(__command, false, default)")]
    [InlineData("Task<List<string?>>", "SELECT notes FROM devices WHERE name = @id", "ReadValuesAsync<string?>(__command, true, default)")]
    [InlineData("Task<List<long?>>", "SELECT length(notes) FROM devices WHERE name = @id", "ReadValuesAsync<long?>(__command, true, default)")]
    [InlineData("Task<DeviceKind>", "SELECT 'Sensor' WHERE @id IS NOT NULL", "ReadValueAsync<global::Sample.Domain.DeviceKind>(__command, false, default)")]
    // A RETURNING of the main statement returns rows: an int is the value returned, not the rows changed (FR-021).
    [InlineData("Task<int>", "DELETE FROM devices WHERE device_id = @id RETURNING length(name)", "ReadValueAsync<int>(__command, false, default)")]
    [InlineData("Task<string>", "INSERT INTO devices (device_id, name) VALUES (@id, 'x') RETURNING device_id", "ReadValueAsync<string>(__command, false, default)")]
    [InlineData("Task<List<string>>", "UPDATE devices SET name = @id RETURNING device_id", "ReadValuesAsync<string>(__command, false, default)")]
    public void ADeclaredQueryOfASingleValue_ReadsItAsQueryValueAsyncDoes(string answer, string sql, string call) {
        var (errors, generated) = Compile(Handler(
            $$"""
              [SqlQuery("{{sql}}")]
              private static partial {{answer}} ValueAsync(ISqlStatementSession db, string id);
              """), Snapshot());

        errors.Should().BeEmpty();
        generated.Should().Contain("global::Elarion.Sql.SqlDeclaredQueries." + call);
    }

    [Fact]
    public void ADeclaredQueryOfOneValue_AnswersTheValueRead_WhichTheReaderNeverAnswersAsNull() {
        var (errors, generated) = Compile(Handler(
            """
            [SqlQuery("SELECT name FROM devices WHERE device_id = @id")]
            private static partial Task<string> NameAsync(ISqlStatementSession db, string id);
            """), Snapshot());

        errors.Should().BeEmpty();
        generated.Should().Contain("return (await global::Elarion.Sql.SqlDeclaredQueries.ReadValueAsync<string>(__command, false, default).ConfigureAwait(false))!;");
    }

    [Fact]
    public void AnEnumOnlyADeclaredQueryReads_IsRegisteredWithTheAssembly() {
        var result = Generate(Handler(
            """
            [SqlQuery("SELECT 'Sensor' WHERE @id IS NOT NULL")]
            private static partial Task<DeviceKind> KindAsync(ISqlStatementSession db, string id);
            """), Snapshot());

        // No record maps DeviceKind; its storage is registered for the declared query's read (spec 0048).
        result.GeneratedTrees.Should().Contain(tree => tree.FilePath.EndsWith("ElarionSqlValues.g.cs", StringComparison.Ordinal)
                                                       && tree.GetText(default).ToString().Contains("global::Sample.Domain.DeviceKind"));
    }

    [Theory]
    [InlineData("Task<Device>", "ReadOneAsync<global::Sample.Domain.Device>(__command, default)")]
    [InlineData("Task<Device?>", "ReadSingleOrDefaultAsync<global::Sample.Domain.Device>(__command, default)")]
    [InlineData("ValueTask<List<Device>>", "ReadAllAsync<global::Sample.Domain.Device>(__command, default)")]
    public void ADeclaredQueryOfASqlRecord_ReadsExactlyOneRow_OneOrNone_OrAll(string answer, string call) {
        var (errors, generated) = Compile(Handler(
            $$"""
              [SqlQuery("SELECT device_id, name, notes FROM devices WHERE device_id = @id")]
              private static partial {{answer}} FindAsync(ISqlStatementSession db, string id);
              """), Snapshot());

        errors.Should().BeEmpty();
        generated.Should().Contain("global::Elarion.Sql.SqlDeclaredQueries." + call);
    }

    [Fact]
    public void ADeclaredQueryOfAPositionalRecord_ReadsEachRowThroughItsConstructor() {
        var (errors, generated) = Compile(Handler(
            """
            [SqlQuery("SELECT device_id, notes FROM devices WHERE name = @id")]
            private static partial Task<List<Sample.Domain.DeviceSummary>> SummariesAsync(ISqlStatementSession db, string id, CancellationToken ct);
            """) + RowTypes, Snapshot());

        errors.Should().BeEmpty();
        generated.Should()
            .Contain("ReadRowsAsync<global::Sample.Domain.DeviceSummary>(__command, static (__reader, __ordinals) => "
                     + "(global::Sample.Domain.DeviceSummary)new global::Sample.Domain.DeviceSummary("
                     + "global::Elarion.Sql.SqlDeclaredQueries.ReadColumn<string>(__reader, __ordinals[0], false), "
                     + "global::Elarion.Sql.SqlDeclaredQueries.ReadColumn<string?>(__reader, __ordinals[1], true)), "
                     + "__SummariesAsync_ElarionSqlISqlStatementSessionStringSystemThreadingCancellationTokenMembers, "
                     + "__SummariesAsync_ElarionSqlISqlStatementSessionStringSystemThreadingCancellationTokenColumns, ct)")
            .And.Contain("private static readonly string[] __SummariesAsync_ElarionSqlISqlStatementSessionStringSystemThreadingCancellationTokenMembers = [\"DeviceId\", \"Notes\"];")
            .And.Contain("private static readonly string[] __SummariesAsync_ElarionSqlISqlStatementSessionStringSystemThreadingCancellationTokenColumns = [\"device_id\", \"notes\"];");
    }

    [Fact]
    public void ADeclaredQueryOfANominalClass_ReadsOneRowOrNull_ThroughItsInitializer() {
        var (errors, generated) = Compile(Handler(
            """
            [SqlQuery("SELECT device_id, name AS display_name FROM devices WHERE device_id = @id")]
            private static partial Task<Sample.Domain.DeviceLine?> LineAsync(ISqlStatementSession db, string id);
            """) + RowTypes, Snapshot());

        errors.Should().BeEmpty();
        generated.Should()
            .Contain("new global::Sample.Domain.DeviceLine() { DeviceId = global::Elarion.Sql.SqlDeclaredQueries.ReadColumn<string>(__reader, __ordinals[0], false), "
                     + "DisplayName = global::Elarion.Sql.SqlDeclaredQueries.ReadColumn<string?>(__reader, __ordinals[1], true) }")
            .And.Contain("Members, __LineAsync_ElarionSqlISqlStatementSessionStringColumns, true, default)")
            .And.NotContain("Computed");
    }

    [Fact]
    public void OverloadsOfADeclaredQueryOfAPlainRowType_Compile() {
        var (errors, _) = Compile(Handler(
            """
            [SqlQuery("SELECT device_id, notes FROM devices WHERE name = @id")]
            private static partial Task<List<DeviceSummary>> SummariesAsync(ISqlStatementSession db, string id);

            [SqlQuery("SELECT device_id, notes FROM devices WHERE length(name) = @id")]
            private static partial Task<List<DeviceSummary>> SummariesAsync(ISqlStatementSession db, int id);

            [SqlQuery("SELECT device_id, notes FROM devices WHERE length(name) = @id OR @id IS NULL")]
            private static partial Task<List<DeviceSummary>> SummariesAsync(ISqlStatementSession db, int? id);
            """) + RowTypes, Snapshot());

        errors.Should().BeEmpty();
    }

    [Fact]
    public void APropertyHiddenByAGetOnlyOne_IsNotAssigned() {
        var (errors, generated) = Compile(Handler(
            """
            [SqlQuery("SELECT device_id FROM devices WHERE name = @id")]
            private static partial Task<List<Renamed>> RenamedAsync(ISqlStatementSession db, string id);
            """) + RowTypes, Snapshot());

        errors.Should().BeEmpty();
        generated.Should().Contain("{ DeviceId = ").And.NotContain("Notes = ");
    }

    [Fact]
    public void ListsOfRows_InCodeWithoutNullableAnnotations_AreRead() {
        var (errors, generated) = Compile(Handler(
            """
            #nullable disable
            [SqlQuery("SELECT device_id, name, notes FROM devices WHERE name = @id")]
            private static partial Task<List<Device>> DevicesAsync(ISqlStatementSession db, string id);

            [SqlQuery("SELECT device_id, notes FROM devices WHERE name = @id")]
            private static partial Task<List<DeviceSummary>> SummariesAsync(ISqlStatementSession db, string id);

            [SqlQuery("SELECT name FROM devices WHERE device_id = @id")]
            private static partial Task<string> NameAsync(ISqlStatementSession db, string id);
            #nullable enable
            """) + RowTypes, Snapshot());

        errors.Should().BeEmpty();
        // A type without annotations may be null: one row or none, NULL as null (FR-018).
        generated.Should().Contain("ReadAllAsync<global::Sample.Domain.Device>(__command, default)")
            .And.Contain("ReadRowsAsync<global::Sample.Domain.DeviceSummary>(")
            .And.Contain("ReadValueAsync<string?>(__command, true, default)");
    }

    [Fact]
    public void APlainRowTypeOfAReferencedAssembly_IsRead() {
        var contracts = CSharpCompilation.Create(
            "Sample.Contracts",
            [CSharpSyntaxTree.ParseText("namespace Sample.Contracts; public sealed record Summary(string DeviceId, string? Notes);", ParseOptions, cancellationToken: TestContext.Current.CancellationToken)],
            CreateMetadataReferences(),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));
        var source = Handler(
            """
            [SqlQuery("SELECT device_id, notes FROM devices WHERE name = @id")]
            private static partial Task<List<Sample.Contracts.Summary>> SummariesAsync(ISqlStatementSession db, string id);
            """);
        var compilation = CreateCompilation(source).AddReferences(contracts.ToMetadataReference());

        Driver(Snapshot()).RunGeneratorsAndUpdateCompilation(compilation, out var output, out var diagnostics,
            TestContext.Current.CancellationToken);

        diagnostics.Should().BeEmpty();
        output.GetDiagnostics(TestContext.Current.CancellationToken).Where(d => d.Severity == DiagnosticSeverity.Error).Should().BeEmpty();
    }

    [Fact]
    public void ADeclaredQueryOfAStructAnsweredAsNullable_ReadsItAsNullable() {
        var (errors, generated) = Compile(Handler(
            """
            [SqlQuery("SELECT name, count(*) AS total FROM devices WHERE name = @id GROUP BY name")]
            private static partial Task<Sample.Domain.DeviceCount?> CountAsync(ISqlStatementSession db, string id);
            """) + RowTypes, Snapshot());

        errors.Should().BeEmpty();
        generated.Should().Contain("ReadRowAsync<global::Sample.Domain.DeviceCount?>(__command, static (__reader, __ordinals) => (global::Sample.Domain.DeviceCount?)new global::Sample.Domain.DeviceCount()");
    }

    [Theory]
    [InlineData("Sample.Domain.TwoWays", "2 public constructors and none without parameters")]
    [InlineData("Sample.Domain.WithList", "'Ids'")]
    [InlineData("Sample.Domain.Ambiguous", "'UserId' and 'User_Id'")]
    [InlineData("Sample.Domain.Base", "abstract")]
    [InlineData("(string Name, int Count)", "tuple")]
    [InlineData("object", "no public constructor parameter or settable property")]
    [InlineData("Dictionary<string, int>", "collection")]
    [InlineData("Device[]", "neither a [SqlRecord], a single value nor a class")]
    public void ATypeThatCannotBeReadAsAPlainRow_IsELSQL076(string type, string expected) {
        var source = Handler(
            $$"""
              [SqlQuery("SELECT device_id FROM devices WHERE name = @id")]
              private static partial Task<List<{{type}}>> RowsAsync(ISqlStatementSession db, string id);
              """) + RowTypes;
        var result = Generate(source, Snapshot());

        var diagnostic = result.Diagnostics.Should().ContainSingle(d => d.Id == "ELSQL076").Which;
        diagnostic.Severity.Should().Be(DiagnosticSeverity.Error);
        diagnostic.GetMessage().Should().Contain("'ListDevices.RowsAsync'").And.Contain(expected);
        source[diagnostic.Location.SourceSpan.Start..].Should().StartWith("SqlQuery(");
        result.GeneratedTrees.Should().NotContain(tree => tree.FilePath.EndsWith(".SqlQuery.g.cs", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("Task<long>", "UPDATE devices SET notes = 'x' WHERE device_id = @id", "an UPDATE without RETURNING")]
    [InlineData("Task<bool>", "DELETE FROM devices WHERE device_id = @id", "a DELETE without RETURNING")]
    [InlineData("Task<int?>", "DELETE FROM devices WHERE device_id = @id", "a DELETE without RETURNING")]
    [InlineData("Task<List<Device>>", "UPDATE devices SET name = (SELECT name FROM devices WHERE device_id = @id)", "an UPDATE without RETURNING")]
    [InlineData("Task<Device?>", "WITH x AS (SELECT @id AS id) DELETE FROM devices WHERE device_id IN (SELECT id FROM x)", "a DELETE without RETURNING")]
    [InlineData("Task<int>", "CALL archive_devices(@id)", "a CALL, which neither returns rows nor changes them")]
    [InlineData("Task<List<string>>", "CALL archive_devices(@id)", "a CALL, which neither returns rows nor changes them")]
    public void AnAnswerThatDoesNotFitWhatTheStatementReturns_IsELSQL074(string answer, string sql, string expected) {
        var source = Handler(
            $$"""
              [SqlQuery("{{sql}}")]
              private static partial {{answer}} RunAsync(ISqlStatementSession db, string id);
              """);
        var result = Generate(source, Snapshot());

        var diagnostic = result.Diagnostics.Should().ContainSingle(d => d.Id == "ELSQL074").Which;
        diagnostic.Severity.Should().Be(DiagnosticSeverity.Error);
        diagnostic.GetMessage().Should().Contain("'ListDevices.RunAsync'").And.Contain("its SQL is " + expected);
        source[diagnostic.Location.SourceSpan.Start..].Should().StartWith("SqlQuery(");
        result.GeneratedTrees.Should().NotContain(tree => tree.FilePath.EndsWith(".SqlQuery.g.cs", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("Task", "SELECT pg_advisory_xact_lock(hashtext(@id))")]
    [InlineData("ValueTask", "CALL archive_devices(@id)")]
    [InlineData("Task", "UPDATE devices SET notes = NULL WHERE device_id = @id")]
    [InlineData("ValueTask", "DELETE FROM devices WHERE device_id = @id RETURNING device_id")]
    public void ADeclaredQueryWithoutAResult_RunsAnyStatement(string answer, string sql) {
        var (errors, generated) = Compile(Handler(
            $$"""
              [SqlQuery("{{sql}}")]
              private static partial {{answer}} RunAsync(ISqlStatementSession db, string id);
              """) + RowTypes, Snapshot());

        errors.Should().BeEmpty();
        generated.Should().Contain($"private static async partial global::System.Threading.Tasks.{answer} RunAsync(")
            .And.Contain("await global::Elarion.Sql.SqlDeclaredQueries.ExecuteAsync(__command, default).ConfigureAwait(false);")
            .And.NotContain(RowsChangedCall);
    }

    [Fact]
    public void ADeclaredQueryOfASingleValue_WithOptionalFilters_AnswersAsTheDeclaredSqlDoes() {
        var (errors, generated) = Compile(Handler(
            """
            [SqlQuery("SELECT count(*) FROM devices WHERE (@name IS NULL OR name = @name)")]
            private static partial Task<long> CountAsync(ISqlStatementSession db, string? name);
            """), Snapshot());

        errors.Should().BeEmpty();
        generated.Should().Contain("var __variant =")
            .And.Contain("return (await global::Elarion.Sql.SqlDeclaredQueries.ReadValueAsync<long>(__command, false, default).ConfigureAwait(false))!;");
    }

    [Fact]
    public void ASingleValue_IsCheckedAgainstItsColumn_ByTypeAndNullability() {
        var described = new SchemaStatement {
            Text = "SELECT sum(length(notes)) FROM devices WHERE name = @p0",
            Parameters = ["text"],
            Columns = [new SchemaStatementColumn { Name = "sum", Type = "int8", Nullable = true }]
        };

        var result = Generate(Handler(
            """
            [SqlQuery("SELECT sum(length(notes)) FROM devices WHERE name = @id")]
            private static partial Task<int> TotalAsync(ISqlStatementSession db, string id);
            """), Snapshot([described]));

        // sum() of an integer is bigint, which int does not hold; and NULL over no row, which int cannot hold.
        result.Diagnostics.Select(d => d.Id).Should().Equal("ELSQL039", "ELSQL040");
        result.Diagnostics[0].GetMessage().Should().Contain("'ListDevices.TotalAsync'").And.Contain("'sum'").And.Contain("'int8'");
    }

    [Fact]
    public void ASingleValueOverOtherThanOneResultColumn_IsELSQL075() {
        var described = new SchemaStatement {
            Text = "SELECT device_id, name FROM devices WHERE name = @p0",
            Parameters = ["text"],
            Columns = [Column("device_id", "text", false), Column("name", "text", false)]
        };

        var result = Generate(Handler(
            """
            [SqlQuery("SELECT device_id, name FROM devices WHERE name = @id")]
            private static partial Task<List<string>> IdsAsync(ISqlStatementSession db, string id);
            """), Snapshot([described]));

        var diagnostic = result.Diagnostics.Should().ContainSingle().Which;
        diagnostic.Id.Should().Be("ELSQL075");
        diagnostic.GetMessage().Should().Contain("'ListDevices.IdsAsync'").And.Contain("'string'").And.Contain("2 result columns");
    }

    [Fact]
    public void APlainRowType_IsCheckedAgainstTheResult_EachMemberAndEachColumn() {
        var described = new SchemaStatement {
            Text = "SELECT device_id, notes AS notes_text, name FROM devices WHERE name = @p0",
            Parameters = ["text"],
            Columns = [Column("device_id", "int4", false), Column("notes_text", "text", true), Column("name", "text", false)]
        };

        var result = Generate(Handler(
            """
            [SqlQuery("SELECT device_id, notes AS notes_text, name FROM devices WHERE name = @id")]
            private static partial Task<List<Sample.Domain.DeviceSummary>> SummariesAsync(ISqlStatementSession db, string id);
            """) + RowTypes, Snapshot([described]));

        // device_id holds no string; Notes has no column; notes_text and name have no member.
        result.Diagnostics.Select(d => d.Id).Should().Equal("ELSQL039", "ELSQL038", "ELSQL077", "ELSQL077");
        result.Diagnostics[1].GetMessage().Should().Contain("'Sample.Domain.DeviceSummary.Notes'").And.Contain("'notes'");
        result.Diagnostics[2].GetMessage().Should().Contain("'ListDevices.SummariesAsync'").And.Contain("'notes_text'");
    }

    [Fact]
    public void APlainRowType_MatchingEveryColumn_ByNameOrSnakeCase_IsClean() {
        var described = new SchemaStatement {
            Text = "SELECT device_id, notes AS \"Notes\" FROM devices WHERE name = @p0",
            Parameters = ["text"],
            Columns = [Column("device_id", "text", false), Column("Notes", "text", true)]
        };

        var result = Generate(Handler(
            """
            [SqlQuery("SELECT device_id, notes AS \"Notes\" FROM devices WHERE name = @id")]
            private static partial Task<List<Sample.Domain.DeviceSummary>> SummariesAsync(ISqlStatementSession db, string id);
            """) + RowTypes, Snapshot([described]));

        result.Diagnostics.Should().BeEmpty();
    }

    [Fact]
    public void TwoResultColumnsOneMemberMatches_IsELSQL076() {
        var described = new SchemaStatement {
            Text = "SELECT device_id, notes, notes AS \"Notes\" FROM devices WHERE name = @p0",
            Parameters = ["text"],
            Columns = [Column("device_id", "text", false), Column("notes", "text", true), Column("Notes", "text", true)]
        };

        var result = Generate(Handler(
            """
            [SqlQuery("SELECT device_id, notes, notes AS \"Notes\" FROM devices WHERE name = @id")]
            private static partial Task<List<DeviceSummary>> SummariesAsync(ISqlStatementSession db, string id);
            """) + RowTypes, Snapshot([described]));

        var diagnostic = result.Diagnostics.Should().ContainSingle().Which;
        diagnostic.Id.Should().Be("ELSQL076");
        diagnostic.GetMessage().Should().Contain("'Notes'").And.Contain("'notes' and 'Notes' both match");
    }

    [Fact]
    public void AStatementReadAsChangingRows_ThatTheDescriptionGivesColumns_IsELSQL074() {
        var described = new SchemaStatement {
            Text = "UPDATE devices SET notes = NULL WHERE name = @p0",
            Parameters = ["text"],
            Columns = [Column("device_id", "text", false)]
        };

        var result = Generate(Handler(
            """
            [SqlQuery("UPDATE devices SET notes = NULL WHERE name = @id")]
            private static partial Task<int> ClearAsync(ISqlStatementSession db, string id);
            """), Snapshot([described]));

        var diagnostic = result.Diagnostics.Should().ContainSingle().Which;
        diagnostic.Id.Should().Be("ELSQL074");
        diagnostic.GetMessage().Should().Contain("describes its statement with result columns");
    }

    [Fact]
    public void AStatementReadAsReturningRows_ThatTheDescriptionGivesNoColumn_IsELSQL074() {
        var described = new SchemaStatement { Text = "SELECT FROM devices WHERE name = @p0", Parameters = ["text"], Columns = [] };

        var result = Generate(Handler(
            """
            [SqlQuery("SELECT FROM devices WHERE name = @id")]
            private static partial Task<List<string>> NothingAsync(ISqlStatementSession db, string id);
            """), Snapshot([described]));

        var diagnostic = result.Diagnostics.Should().ContainSingle().Which;
        diagnostic.Id.Should().Be("ELSQL074");
        diagnostic.GetMessage().Should().Contain("no result column");
    }

    [Fact]
    public void ADeclaredQueryWithoutAResult_IsNotCheckedAgainstTheResult() {
        var described = new SchemaStatement {
            Text = "SELECT device_id, name FROM devices WHERE name = @p0",
            Parameters = ["text"],
            Columns = [Column("device_id", "text", false), Column("name", "text", false)]
        };

        var result = Generate(Handler(
            """
            [SqlQuery("SELECT device_id, name FROM devices WHERE name = @id")]
            private static partial Task TouchAsync(ISqlStatementSession db, string id);
            """), Snapshot([described]));

        result.Diagnostics.Should().BeEmpty();
    }

    [Fact]
    public void TheDeclaredQueryPipeline_OfAPlainRowType_IsReusedAfterAnIrrelevantEdit() {
        GeneratorCacheAssert.ReusesOutputsAfterIrrelevantEdit(
            new SqlRecordMapperGenerator(),
            Handler(
                """
                [SqlQuery("SELECT device_id, notes FROM devices WHERE name = @id")]
                private static partial Task<List<Sample.Domain.DeviceSummary>> SummariesAsync(ISqlStatementSession db, string id);
                """) + RowTypes,
            "SqlDeclaredQueries", "SqlDeclaredQueriesChecked", "SqlDeclaredQueryRules");
    }
}
