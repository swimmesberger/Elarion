using AwesomeAssertions;
using Elarion.Migrations;
using Elarion.Sql.Generators;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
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
            private static partial SqlQuery<List<Device>> Search(string? name, string? notes);
            """), Snapshot());

        errors.Should().BeEmpty();
        Variants(generated).Should().Equal(
            ($"{Select} WHERE (TRUE) AND (TRUE) ORDER BY device_id",
                $"{Select} WHERE (TRUE) AND (TRUE) ORDER BY device_id", ""),
            ($"{Select} WHERE (name = @name) AND (TRUE) ORDER BY device_id",
                $"{Select} WHERE (name = $1) AND (TRUE) ORDER BY device_id", "0"),
            // Each variant binds exactly the placeholders it names, in the order its positional text numbers them.
            ($"{Select} WHERE (TRUE) AND (notes ILIKE @notes) ORDER BY device_id",
                $"{Select} WHERE (TRUE) AND (notes ILIKE $1) ORDER BY device_id", "1"),
            ($"{Select} WHERE (name = @name) AND (notes ILIKE @notes) ORDER BY device_id",
                $"{Select} WHERE (name = $1) AND (notes ILIKE $2) ORDER BY device_id", "0, 1"));
        generated.Should().Contain("[0, 1],\n            null,");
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
              private static partial SqlQuery<List<Device>> Search(string? name, string? notes);
              """), Snapshot());

        errors.Should().BeEmpty();
        Variants(generated)[mask].Named.Should().Be($"{Select} {expected}");
    }

    [Fact]
    public void AParameterTestedInTwoFilters_GivesTwoVariants_NotFour() {
        var (errors, generated) = Compile(Handler(
            """
            [SqlQuery("SELECT device_id, name, notes FROM devices WHERE (@name IS NULL OR name = @name) AND (@name IS NULL OR notes = @name)")]
            private static partial SqlQuery<List<Device>> Search(string? name);
            """), Snapshot());

        errors.Should().BeEmpty();
        Variants(generated).Should().HaveCount(2);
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
              private static partial SqlQuery<List<Device>> Search(string? name, string? notes);
              """), null);

        Variants(Emitted(result)).Should().ContainSingle().Which.Named.Should().Be($"{Select} {where}");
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
            private static partial SqlQuery<List<Device>> ByName(string name);

            [SqlQuery("SELECT device_id, name, notes FROM devices WHERE (@notes IS NULL OR notes = @notes) AND @notes::text IS NULL", FoldOptionalFilters = false)]
            private static partial SqlQuery<List<Device>> ByNotes(string? notes);
            """), null);

        result.Diagnostics.Should().BeEmpty();
        Variants(Emitted(result)).Select(v => v.Named).Should().Equal(
            $"{Select} WHERE (@name IS NULL OR name = @name)",
            $"{Select} WHERE (@notes IS NULL OR notes = @notes) AND @notes::text IS NULL");
    }

    [Fact]
    public void OptionalFiltersOverMoreThanFiveParameters_AreAWarning_AndRunAsOneText() {
        var result = Generate(Handler(
            """
            [SqlQuery("SELECT device_id, name, notes FROM devices WHERE (@a IS NULL OR name = @a) AND (@b IS NULL OR name = @b) AND (@c IS NULL OR name = @c) AND (@d IS NULL OR name = @d) AND (@e IS NULL OR name = @e) AND (@f IS NULL OR name = @f)")]
            private static partial SqlQuery<List<Device>> Search(
                string? a, string? b, string? c, string? d, string? e, string? f);
            """), null);

        var warning = result.Diagnostics.Should().ContainSingle().Which;
        warning.Id.Should().Be("ELSQL072");
        warning.Severity.Should().Be(DiagnosticSeverity.Warning);
        warning.GetMessage().Should().Contain("over 6 parameters").And.Contain("at most 5");
        Variants(Emitted(result)).Should().ContainSingle();
    }

    [Fact]
    public void ConvertedEnumAndValueTypeFilters_Compile_TestingTheValueAsItIsBound() {
        var (errors, generated) = Compile(Handler(
            """
            [SqlQuery("SELECT device_id, name, notes FROM devices WHERE (@kind IS NULL OR name = @kind) AND (@since IS NULL OR notes::date >= @since) AND (@limit IS NULL OR length(name) < @limit)")]
            private static partial SqlQuery<List<Device>> Search(DeviceKind? kind, DateOnly? since, int? limit);
            """), Snapshot());

        errors.Should().BeEmpty();
        Variants(generated).Should().HaveCount(8);
        generated.Should().Contain("[0, 1, 2],\n            null,");
    }

    [Fact]
    public void EachVariant_IsRegisteredAsAFixedTextStatement() {
        var catalog = Catalog(Generate(Handler(
            """
            [SqlQuery("SELECT device_id, name, notes FROM devices WHERE (@name IS NULL OR name = @name) AND device_id <> @id")]
            private static partial SqlQuery<List<Device>> Search(string id, string? name);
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
            private static partial SqlQuery<List<Device>> Search(string? name);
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
                private static partial SqlQuery<List<Device>> Search(string? name);
                """),
            "SqlDeclaredQueries", "SqlDeclaredQueriesChecked");
    }

    private static string Emitted(GeneratorDriverRunResult result) {
        return string.Join("\n", result.GeneratedTrees
            .Where(tree => tree.FilePath.EndsWith(".SqlQuery.g.cs", StringComparison.Ordinal))
            .Select(tree => tree.GetText().ToString())).Replace("\r\n", "\n");
    }

    // The texts of a definition, a variant at the index its mask names.
    private static IReadOnlyList<(string Named, string Positional, string Parameters)> Variants(string generated) {
        return [
            .. CSharpSyntaxTree.ParseText(generated, ParseOptions, cancellationToken: TestContext.Current.CancellationToken)
                .GetRoot(TestContext.Current.CancellationToken).DescendantNodes().OfType<ObjectCreationExpressionSyntax>()
                .Where(creation => creation.Type.ToString().EndsWith(".SqlQueryText", StringComparison.Ordinal))
                .Select(creation => creation.ArgumentList!.Arguments)
                .Select(arguments => (Literal(arguments[0]), Literal(arguments[1]), arguments[2].ToString().Trim('[', ']')))
        ];

        static string Literal(ArgumentSyntax argument) {
            return ((LiteralExpressionSyntax)argument.Expression).Token.ValueText;
        }
    }
}
