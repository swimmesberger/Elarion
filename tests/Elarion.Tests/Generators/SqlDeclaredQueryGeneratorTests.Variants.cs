using AwesomeAssertions;
using Elarion.Migrations;
using Elarion.Sql.Generators;
using Microsoft.CodeAnalysis;
using Xunit;

namespace Elarion.Tests.Generators;

/// <summary>
/// Optional filters in declared queries (spec 0044): the query variants written for <c>(@p IS NULL OR condition)</c>,
/// the shapes folded inside complex SQL, the shapes left as written, ELSQL072 and ELSQL073, and the variants as
/// fixed-text statements.
/// </summary>
public sealed partial class SqlDeclaredQueryGeneratorTests {
    private const string Select = "SELECT device_id, name, notes FROM devices";

    [Fact]
    public void TwoOptionalFilters_FoldIntoFourVariants_ChosenByTheBoundValues() {
        var (errors, generated) = Compile(Handler(
            """
            [SqlQuery("SELECT device_id, name, notes FROM devices WHERE (@name IS NULL OR name = @name) AND (@notes IS NULL OR notes ILIKE @notes) ORDER BY device_id")]
            private static partial Task<List<Device>> SearchAsync(ISqlStatementSession db, string? name, string? notes, CancellationToken ct);
            """), Snapshot());

        errors.Should().BeEmpty();
        generated.Should()
            .Contain($"0 => \"{Select} WHERE (TRUE) AND (TRUE) ORDER BY device_id\",")
            .And.Contain($"1 => \"{Select} WHERE (name = @name) AND (TRUE) ORDER BY device_id\",")
            .And.Contain($"2 => \"{Select} WHERE (TRUE) AND (notes ILIKE @notes) ORDER BY device_id\",")
            .And.Contain($"_ => \"{Select} WHERE (name = @name) AND (notes ILIKE @notes) ORDER BY device_id\",")
            .And.Contain($"2 => \"{Select} WHERE (TRUE) AND (notes ILIKE $1) ORDER BY device_id\",")
            .And.Contain($"_ => \"{Select} WHERE (name = $1) AND (notes ILIKE $2) ORDER BY device_id\",")
            .And.Contain("var __variant = (__value0 is null or global::System.DBNull ? 0 : 1) | (__value1 is null or global::System.DBNull ? 0 : 2);")
            .And.NotContain("const string __named");
        // Each variant binds exactly the placeholders it names, in the order its positional text numbers them.
        var flat = System.Text.RegularExpressions.Regex.Replace(generated, @"\s+", " ");
        flat.Should()
            .Contain("case 0: global::Elarion.Sql.SqlDeclaredQueries.Notify(__command, __named, __isPositional, []); break;")
            .And.Contain("case 2: __command.Parameters.Add(__Bind1(__command, __isPositional, notes, __value1)); "
                         + "global::Elarion.Sql.SqlDeclaredQueries.Notify(__command, __named, __isPositional, [\"notes\"]); break;");
    }

    [Theory]
    // A filter inside another filter's condition folds with it.
    [InlineData("WHERE (@name IS NULL OR (name = @name AND (@notes IS NULL OR notes = @notes)))", 0, "WHERE (TRUE)")]
    [InlineData("WHERE (@name IS NULL OR (name = @name AND (@notes IS NULL OR notes = @notes)))", 1, "WHERE ((name = @name AND (TRUE)))")]
    [InlineData("WHERE (@name IS NULL OR (name = @name AND (@notes IS NULL OR notes = @notes)))", 3, "WHERE ((name = @name AND (notes = @notes)))")]
    // In a subquery, a common table expression, a CASE, under NOT, as a function's only argument.
    [InlineData("WHERE device_id IN (SELECT device_id FROM devices WHERE (@name IS NULL OR name = @name)) AND (@notes IS NULL OR notes = @notes)", 0,
        "WHERE device_id IN (SELECT device_id FROM devices WHERE (TRUE)) AND (TRUE)")]
    [InlineData("WHERE device_id IN (WITH n AS (SELECT device_id FROM devices WHERE (@name IS NULL OR name = @name)) SELECT device_id FROM n) AND (@notes IS NULL OR notes = @notes)", 1,
        "WHERE device_id IN (WITH n AS (SELECT device_id FROM devices WHERE (name = @name)) SELECT device_id FROM n) AND (TRUE)")]
    [InlineData("WHERE CASE WHEN (@name IS NULL OR name = @name) THEN true ELSE false END AND NOT (@notes IS NULL OR notes = @notes)", 1,
        "WHERE CASE WHEN (name = @name) THEN true ELSE false END AND NOT (TRUE)")]
    [InlineData("WHERE coalesce((@name IS NULL OR name = @name), false) AND (@notes IS NULL OR notes = @notes)", 2,
        "WHERE coalesce((TRUE), false) AND (notes = @notes)")]
    // Keywords in any case, a comment inside the guard, a condition over several lines.
    [InlineData("WHERE (@name is Null /* by name */ or name = @name) AND (@notes IS NULL OR\n  notes = @notes\n  OR notes IS NULL)", 3,
        "WHERE (name = @name) AND (notes = @notes\n  OR notes IS NULL)")]
    // A parameter tested twice is one bit; one named outside its filter stays bound where the filter folds away.
    [InlineData("WHERE (@name IS NULL OR name = @name) AND (@name IS NULL OR device_id <> @name) AND (@notes IS NULL OR notes = @notes)", 1,
        "WHERE (name = @name) AND (device_id <> @name) AND (TRUE)")]
    [InlineData("WHERE (@name IS NULL OR name = @name) AND device_id <> @name AND (@notes IS NULL OR notes = @notes)", 0,
        "WHERE (TRUE) AND device_id <> @name AND (TRUE)")]
    public void AnOptionalFilter_FoldsWhereverItStands(string where, int mask, string expected) {
        var (errors, generated) = Compile(Handler(
            $$"""
              [SqlQuery("{{Select}} {{where.Replace("\n", "\\n")}}")]
              private static partial Task<List<Device>> SearchAsync(ISqlStatementSession db, string? name, string? notes);
              """), Snapshot());

        errors.Should().BeEmpty();
        var label = mask == 3 ? "_" : mask.ToString(System.Globalization.CultureInfo.InvariantCulture);
        generated.Should().Contain($"{label} => {SqlLiteral($"{Select} {expected}")},");
    }

    [Fact]
    public void AParameterTestedInTwoFilters_GivesTwoVariants_NotFour() {
        var (errors, generated) = Compile(Handler(
            """
            [SqlQuery("SELECT device_id, name, notes FROM devices WHERE (@name IS NULL OR name = @name) AND (@name IS NULL OR notes = @name)")]
            private static partial Task<List<Device>> SearchAsync(ISqlStatementSession db, string? name);
            """), Snapshot());

        errors.Should().BeEmpty();
        generated.Should().Contain("case 1:").And.NotContain("case 2:");
    }

    [Theory]
    // In a string, a comment, a dollar quote: no code, nothing to fold, nothing to say.
    [InlineData("WHERE name = @name AND notes = @notes AND device_id <> '(@name IS NULL OR 1)'", null)]
    [InlineData("WHERE name = @name AND notes = @notes -- (@name IS NULL OR 1)", null)]
    [InlineData("WHERE name = @name AND notes = @notes AND device_id <> $q$(@name IS NULL OR 1)$q$", null)]
    // Not the exact shape: said once, as information.
    [InlineData("WHERE (@name::text IS NULL OR name = @name) AND notes = @notes", "name")]
    [InlineData("WHERE (NOT @name IS NULL OR name = @name) AND notes = @notes", "name")]
    [InlineData("WHERE (name = @name OR @name IS NULL) AND notes = @notes", "name")]
    [InlineData("WHERE @name IS NULL OR name = @name AND notes = @notes", "name")]
    [InlineData("WHERE (@name IS NULL OR name = @name, 1) IS NOT NULL AND notes = @notes", "name")]
    public void AShapeThatIsNotAnOptionalFilter_RunsAsWritten(string where, string? reported) {
        var result = Generate(Handler(
            $$"""
              [SqlQuery("{{Select}} {{where}}")]
              private static partial Task<List<Device>> SearchAsync(ISqlStatementSession db, string? name, string? notes);
              """), null);

        Emitted(result).Should().Contain($"const string __named = {SqlLiteral($"{Select} {where}")};");
        var notes = result.Diagnostics.Where(d => d.Id == "ELSQL073").ToList();
        if (reported is null) {
            notes.Should().BeEmpty();
        }
        else {
            var note = notes.Should().ContainSingle().Which;
            note.Severity.Should().Be(DiagnosticSeverity.Info);
            note.GetMessage().Should().Contain($"'@{reported} IS NULL'");
        }
    }

    [Fact]
    public void AGuardOnANonNullableParameter_OrAQueryThatOptsOut_RunsAsWritten_Silently() {
        var result = Generate(Handler(
            """
            [SqlQuery("SELECT device_id, name, notes FROM devices WHERE (@name IS NULL OR name = @name)")]
            private static partial Task<List<Device>> ByNameAsync(ISqlStatementSession db, string name);

            [SqlQuery("SELECT device_id, name, notes FROM devices WHERE (@notes IS NULL OR notes = @notes) AND @notes::text IS NULL", FoldOptionalFilters = false)]
            private static partial Task<List<Device>> ByNotesAsync(ISqlStatementSession db, string? notes);
            """), null);

        result.Diagnostics.Should().BeEmpty();
        var emitted = Emitted(result);
        emitted.Should().Contain($"const string __named = \"{Select} WHERE (@name IS NULL OR name = @name)\";")
            .And.Contain($"const string __named = \"{Select} WHERE (@notes IS NULL OR notes = @notes) AND @notes::text IS NULL\";");
    }

    [Fact]
    public void OptionalFiltersOverMoreThanFiveParameters_AreAWarning_AndRunAsOneText() {
        var result = Generate(Handler(
            """
            [SqlQuery("SELECT device_id, name, notes FROM devices WHERE (@a IS NULL OR name = @a) AND (@b IS NULL OR name = @b) AND (@c IS NULL OR name = @c) AND (@d IS NULL OR name = @d) AND (@e IS NULL OR name = @e) AND (@f IS NULL OR name = @f)")]
            private static partial Task<List<Device>> SearchAsync(ISqlStatementSession db, string? a, string? b, string? c, string? d, string? e, string? f);
            """), null);

        var warning = result.Diagnostics.Should().ContainSingle().Which;
        warning.Id.Should().Be("ELSQL072");
        warning.Severity.Should().Be(DiagnosticSeverity.Warning);
        warning.GetMessage().Should().Contain("over 6 parameters").And.Contain("at most 5");
        Emitted(result).Should().Contain("const string __named = ");
    }

    [Fact]
    public void ConvertedEnumAndValueTypeFilters_Compile_TestingTheValueAsItIsBound() {
        var (errors, generated) = Compile(Handler(
            """
            [SqlQuery("SELECT device_id, name, notes FROM devices WHERE (@kind IS NULL OR name = @kind) AND (@since IS NULL OR notes::date >= @since) AND (@limit IS NULL OR length(name) < @limit)")]
            private static partial Task<List<Device>> SearchAsync(ISqlStatementSession db, DeviceKind? kind, DateOnly? since, int? limit, CancellationToken ct);
            """), Snapshot());

        errors.Should().BeEmpty();
        generated.Should().Contain("case 7:").And.Contain("_ => ")
            .And.Contain("(__value2 is null or global::System.DBNull ? 0 : 4)");
    }

    [Fact]
    public void EachVariant_IsRegisteredAsAFixedTextStatement() {
        var catalog = Catalog(Generate(Handler(
            """
            [SqlQuery("SELECT device_id, name, notes FROM devices WHERE (@name IS NULL OR name = @name) AND device_id <> @id")]
            private static partial Task<List<Device>> SearchAsync(ISqlStatementSession db, string id, string? name);
            """), Snapshot()));

        catalog.Should().Contain($"{Select} WHERE (TRUE) AND device_id <> @p0")
            .And.Contain($"{Select} WHERE (name = @p0) AND device_id <> @p1")
            .And.NotContain(text => text.Contains("IS NULL OR", StringComparison.Ordinal));
    }

    [Fact]
    public void AVariantThatBreaksACheck_IsReportedOnce() {
        // Both variants select a column the record does not map: one ELSQL038, not two.
        var statements = new[] { $"{Select} WHERE (TRUE)", $"{Select} WHERE (name = @p0)" }
            .Select(text => new SchemaStatement {
                Text = text,
                Parameters = text.Contains("@p0", StringComparison.Ordinal) ? ["text"] : [],
                Columns = [Column("device_id", "text", false), Column("notes", "text", true)]
            }).ToList();

        var result = Generate(Handler(
            """
            [SqlQuery("SELECT device_id, name, notes FROM devices WHERE (@name IS NULL OR name = @name)")]
            private static partial Task<List<Device>> SearchAsync(ISqlStatementSession db, string? name);
            """), Snapshot(statements));

        result.Diagnostics.Select(d => d.Id).Should().Equal("ELSQL038");
    }

    [Fact]
    public void TheVariantPipeline_IsReusedAfterAnIrrelevantEdit() {
        GeneratorCacheAssert.ReusesOutputsAfterIrrelevantEdit(
            new SqlRecordMapperGenerator(),
            Handler(
                """
                [SqlQuery("SELECT device_id, name, notes FROM devices WHERE (@name IS NULL OR name = @name)")]
                private static partial Task<List<Device>> SearchAsync(ISqlStatementSession db, string? name);
                """),
            "SqlDeclaredQueries", "SqlDeclaredQueriesChecked");
    }

    private static string Emitted(GeneratorDriverRunResult result) {
        return string.Join("\n", result.GeneratedTrees
            .Where(tree => tree.FilePath.EndsWith(".SqlQuery.g.cs", StringComparison.Ordinal))
            .Select(tree => tree.GetText().ToString())).Replace("\r\n", "\n");
    }

    private static string SqlLiteral(string text) {
        return Microsoft.CodeAnalysis.CSharp.SymbolDisplay.FormatLiteral(text, quote: true);
    }
}
