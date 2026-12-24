using AwesomeAssertions;
using Elarion.Migrations;
using Elarion.Sql.Generators;
using Microsoft.CodeAnalysis;
using Xunit;

namespace Elarion.Tests.Generators;

/// <summary>Declared queries whose method takes a <c>SqlBatch</c> (spec 0103, FR-028 to FR-031).</summary>
public sealed partial class SqlDeclaredQueryGeneratorTests {
    [Fact]
    public void ADeclaredQueryInABatch_AddsItsStatement_AndIsNotAsync() {
        var (errors, generated) = Compile(Handler(
            """
            [SqlQuery("SELECT device_id, name, notes FROM devices WHERE name = @name OR device_id = @id OR notes = @name")]
            private static partial SqlBatchResult<List<Device>> ByName(SqlBatch batch, string id, string? name);
            """), Snapshot());

        errors.Should().BeEmpty();
        generated.Should().Contain(
                "private static partial global::Elarion.Sql.SqlBatchResult<global::System.Collections.Generic.List<global::Sample.Domain.Device>> ByName(global::Elarion.Sql.SqlBatch batch, string id, string? name) {")
            .And.Contain("WHERE name = @name OR device_id = @id OR notes = @name")
            .And.Contain("WHERE name = $1 OR device_id = $2 OR notes = $1")
            .And.Contain("SqlDeclaredQueries.AddToBatch<global::System.Collections.Generic.List<global::Sample.Domain.Device>>(batch, ")
            .And.Contain("ReadAllAsync<global::Sample.Domain.Device>(__result, __cancellation)")
            .And.NotContain("await").And.NotContain("GetConnectionAsync");
    }

    [Theory]
    [InlineData("SqlBatchResult<Device?>", "SELECT device_id, name, notes FROM devices WHERE device_id = @id")]
    [InlineData("SqlBatchResult<Device>", "SELECT device_id, name, notes FROM devices WHERE device_id = @id")]
    [InlineData("SqlBatchResult<long>", "SELECT count(*) FROM devices WHERE device_id = @id")]
    [InlineData("SqlBatchResult<string>", "SELECT name FROM devices WHERE device_id = @id")]
    [InlineData("SqlBatchResult<string?>", "SELECT notes FROM devices WHERE device_id = @id")]
    [InlineData("SqlBatchResult<DeviceKind?>", "SELECT notes FROM devices WHERE device_id = @id")]
    [InlineData("SqlBatchResult<List<string?>>", "SELECT notes FROM devices WHERE device_id = @id")]
    [InlineData("SqlBatchResult<List<Line>>", "SELECT device_id, notes FROM devices WHERE device_id = @id")]
    [InlineData("SqlBatchResult<Line?>", "SELECT device_id, notes FROM devices WHERE device_id = @id")]
    [InlineData("SqlBatchResult<Line>", "SELECT device_id, notes FROM devices WHERE device_id = @id")]
    [InlineData("SqlBatchResult<int>", "DELETE FROM devices WHERE device_id = @id")]
    [InlineData("SqlBatchResult", "DELETE FROM devices WHERE device_id = @id")]
    [InlineData("SqlBatchResult", "SELECT pg_advisory_xact_lock(hashtext(@id))")]
    public void EveryAnswerOfADeclaredQuery_CompilesInABatch_WithoutAWarning(string answer, string sql) {
        var (errors, generated) = Compile(Handler(
            $$"""
              public sealed record Line(string DeviceId, string? Notes);

              [SqlQuery("{{sql}}")]
              public static partial {{answer}} Run(this SqlBatch batch, string id);

              // The same query on the session, beside it.
              [SqlQuery("{{sql}}")]
              public static partial {{answer.Replace("SqlBatchResult", "Task", StringComparison.Ordinal)}} Run(ISqlStatementSession db, string id);
              """).Replace("public sealed partial class ListDevices", "public static partial class ListDevices", StringComparison.Ordinal),
            Snapshot());

        errors.Should().BeEmpty();
        generated.Should().Contain("Run(this global::Elarion.Sql.SqlBatch batch, string id)");
    }

    [Theory]
    [InlineData("private static partial Task<List<Device>> Query(SqlBatch batch, string id);", "SqlBatchResult<T>")]
    [InlineData("private static partial List<Device> Query(SqlBatch batch, string id);", "SqlBatchResult<T>")]
    [InlineData("private static partial SqlBatchResult<List<Device>> Query(ISqlStatementSession db, string id);", "must take a SqlBatch")]
    [InlineData("private static partial SqlBatchResult Query(ISqlStatementSession db, string id);", "must take a SqlBatch")]
    [InlineData("private static partial SqlBatchResult<List<Device>> Query(SqlBatch batch, string id, CancellationToken ct);", "RunAsync")]
    [InlineData("private static partial SqlBatchResult<List<Device?>> Query(SqlBatch batch, string id);", "a row is never null")]
    public void ABatchPairedWithAnotherAnswer_IsELSQL070(string method, string expected) {
        var result = Generate(Handler(
            $$"""
              [SqlQuery("SELECT device_id, name, notes FROM devices WHERE device_id = @id")]
              {{method}}
              """), Snapshot());

        var diagnostic = result.Diagnostics.Should().ContainSingle().Which;
        diagnostic.Id.Should().Be("ELSQL070");
        diagnostic.GetMessage().Should().Contain(expected);
    }

    [Theory]
    [InlineData("SqlBatchResult<List<Device>>", "DELETE FROM devices WHERE device_id = @id")]
    [InlineData("SqlBatchResult<int>", "SET search_path TO @id")]
    public void AnAnswerInABatch_ThatDoesNotFitTheStatement_IsELSQL074_AndNamesTheBatchsForm(string answer, string sql) {
        var result = Generate(Handler(
            $$"""
              [SqlQuery("{{sql}}")]
              private static partial {{answer}} Query(SqlBatch batch, string id);
              """), Snapshot());

        var diagnostic = result.Diagnostics.Should().ContainSingle().Which;
        diagnostic.Id.Should().Be("ELSQL074");
        diagnostic.GetMessage().Should().Contain("SqlBatchResult without a type argument").And.NotContain("Task");
    }

    [Fact]
    public void ADeclaredQueryInABatch_IsDescribedAndChecked_AsOnTheSession() {
        const string text = "SELECT device_id, notes FROM devices WHERE device_id = @p0";
        var source = Handler(
            """
            [SqlQuery("SELECT device_id, notes FROM devices WHERE device_id = @id")]
            private static partial SqlBatchResult<List<Device>> ById(SqlBatch batch, string id);
            """);
        var described = new SchemaStatement {
            Text = text,
            Parameters = ["text"],
            Columns = [Column("device_id", "text", false), Column("notes", "text", true)]
        };

        Catalog(Generate(source, Snapshot())).Should().Contain(text);
        Generate(source, Snapshot([described])).Diagnostics.Select(d => d.Id).Should().Equal("ELSQL038");
    }

    [Fact]
    public void ADeclaredQueryInABatch_TheDatabaseRefuses_IsELSQL037() {
        var refused = new SchemaStatement {
            Text = "SELECT device_id, name, notes FROM devices WHERE colour = @p0",
            Error = new SchemaStatementError("42703", "column \"colour\" does not exist")
        };

        var result = Generate(Handler(
            """
            [SqlQuery("SELECT device_id, name, notes FROM devices WHERE colour = @colour")]
            private static partial SqlBatchResult<List<Device>> OfColour(SqlBatch batch, string colour);
            """), Snapshot([refused]));

        var diagnostic = result.Diagnostics.Should().ContainSingle().Which;
        diagnostic.Id.Should().Be("ELSQL037");
        diagnostic.Severity.Should().Be(DiagnosticSeverity.Error);
    }

    [Theory]
    [InlineData("Task<int>")]
    [InlineData("SqlBatchResult<int>")]
    public void AMethodWithoutParameters_IsELSQL070(string answer) {
        var result = Generate(Handler(
            $$"""
              [SqlQuery("DELETE FROM devices")]
              private static partial {{answer}} Clear();
              """), Snapshot());

        result.Diagnostics.Should().NotBeEmpty().And.OnlyContain(d => d.Id == "ELSQL070");
        result.Diagnostics.Should().Contain(d => d.GetMessage().Contains("a SqlBatch"));
    }

    [Fact]
    public void ADeclaredQueryInABatch_WithOptionalFiltersAndAnArray_TakesItsValuesAtTheCall() {
        var (errors, generated) = Compile(Handler(
            """
            [SqlQuery("SELECT device_id, name, notes FROM devices WHERE (@name IS NULL OR name = @name) AND device_id = ANY(@ids)")]
            private static partial SqlBatchResult<List<Device>> Search(SqlBatch batch, string? name, IReadOnlyList<string> ids);
            """), Snapshot());

        errors.Should().BeEmpty();
        generated.Should().Contain("WHERE (TRUE) AND device_id = ANY(@ids)").And.Contain("RequireArrayParameters(");
        // Computed before the function that binds them when the batch runs.
        generated.IndexOf("ArrayValue<string>(ids", StringComparison.Ordinal).Should().BePositive()
            .And.BeLessThan(generated.IndexOf("AddToBatch", StringComparison.Ordinal));
    }

    [Fact]
    public void TheDeclaredQueryPipeline_OfABatch_IsReusedAfterAnIrrelevantEdit() {
        GeneratorCacheAssert.ReusesOutputsAfterIrrelevantEdit(
            new SqlRecordMapperGenerator(),
            Handler(
                """
                [SqlQuery("SELECT device_id, name, notes FROM devices WHERE device_id = @id")]
                private static partial SqlBatchResult<List<Device>> ById(SqlBatch batch, string id);
                """),
            "SqlDeclaredQueries", "SqlDeclaredQueriesChecked");
    }
}
