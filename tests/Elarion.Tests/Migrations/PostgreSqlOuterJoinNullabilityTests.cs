using AwesomeAssertions;
using Elarion.Sql.PostgreSql;
using Xunit;

namespace Elarion.Tests.Migrations;

/// <summary>
/// ADR-0176 and spec 0040, FR-016: the result columns a generic plan reads from the nullable side of an outer join, as
/// <c>EXPLAIN (VERBOSE, GENERIC_PLAN, FORMAT JSON)</c> on PostgreSQL 18 answers for the plan shapes of each join type.
/// </summary>
public sealed class PostgreSqlOuterJoinNullabilityTests {
    private static string Plan(string root) {
        return $$"""[{ "Plan": {{root}} }]""";
    }

    private static string Scan(string relationship, string alias, string outputs) {
        return $$"""{ "Node Type": "Seq Scan", "Parent Relationship": "{{relationship}}", "Alias": "{{alias}}", "Output": [{{outputs}}] }""";
    }

    private static string Join(string type, string outputs, string outer, string inner) {
        return $$"""{ "Node Type": "Hash Join", "Join Type": "{{type}}", "Output": [{{outputs}}], "Plans": [{{outer}}, { "Node Type": "Hash", "Parent Relationship": "Inner", "Plans": [{{inner}}] }] }""";
    }

    [Fact]
    public void LeftJoin_UnderASort_MarksTheInnerSidesColumns() {
        // SELECT o.id, c.name AS client, o.total FROM ex_o o LEFT JOIN ex_c c ON c.id = o.client_id ORDER BY o.id
        var plan = Plan($$"""
            { "Node Type": "Sort", "Output": ["o.id", "c.name", "o.total"], "Sort Key": ["o.id"], "Plans": [
              {{Join("Left", "\"o.id\", \"c.name\", \"o.total\"", Scan("Outer", "o", "\"o.id\""), Scan("Outer", "c", "\"c.name\""))
                .Replace("\"Node Type\": \"Hash Join\"", "\"Node Type\": \"Hash Join\", \"Parent Relationship\": \"Outer\"")}}
            ] }
            """);

        PostgreSqlMigrationDatabaseTools.OuterJoinColumns(plan, 3).Should().BeEquivalentTo([1]);
    }

    [Fact]
    public void RightJoin_MarksTheOuterSide_AndFullJoinBoth() {
        var right = Plan(Join("Right", "\"o.id\", \"c.name\"", Scan("Outer", "o", "\"o.id\""), Scan("Outer", "c", "\"c.name\"")));
        var full = Plan(Join("Full", "\"o.id\", \"c.name\"", Scan("Outer", "o", "\"o.id\""), Scan("Outer", "c", "\"c.name\"")));

        PostgreSqlMigrationDatabaseTools.OuterJoinColumns(right, 2).Should().BeEquivalentTo([0]);
        PostgreSqlMigrationDatabaseTools.OuterJoinColumns(full, 2).Should().BeEquivalentTo([0, 1]);
    }

    [Fact]
    public void InnerJoinAnExpressionAndAQuotedAlias_AreReadAsTheyAre() {
        var inner = Plan(Join("Inner", "\"o.id\", \"c.name\"", Scan("Outer", "o", "\"o.id\""), Scan("Outer", "c", "\"c.name\"")));
        var expression = Plan(Join("Left", "\"o.id\", \"COALESCE(c.name, 'none'::text)\", \"\\\"Client\\\".code\"",
            Scan("Outer", "o", "\"o.id\""),
            Join("Inner", "\"c.name\"", Scan("Outer", "c", "\"c.name\""), Scan("Outer", "Client", "\"\\\"Client\\\".code\""))));

        PostgreSqlMigrationDatabaseTools.OuterJoinColumns(inner, 2).Should().BeEmpty();
        PostgreSqlMigrationDatabaseTools.OuterJoinColumns(expression, 3).Should().BeEquivalentTo([2]);
    }

    [Theory]
    [InlineData("SELECT a FROM t WHERE x = @p0 AND y IN (@p1) LIMIT @p10", "SELECT a FROM t WHERE x = $1 AND y IN ($2) LIMIT $11")]
    [InlineData("SELECT '@p0', \"@p1\", E'\\'@p2', $q$ @p3 $q$, $$@p4$$ FROM t WHERE x=@p5",
        "SELECT '@p0', \"@p1\", E'\\'@p2', $q$ @p3 $q$, $$@p4$$ FROM t WHERE x=$6")]
    [InlineData("SELECT 1 -- @p0\nFROM t /* @p1 /* @p2 */ */ WHERE x = @p3", "SELECT 1 -- @p0\nFROM t /* @p1 /* @p2 */ */ WHERE x = $4")]
    [InlineData("SELECT a @> b, @pa, x@p0, @@p0, 'it''s @p0' FROM t", "SELECT a @> b, @pa, x@p0, @@p0, 'it''s @p0' FROM t")]
    // A declared query is registered as its positional text (spec 0043, FR-017): planned as it is.
    [InlineData("SELECT a FROM t WHERE x = $1 AND y = $2 OR z = $1", "SELECT a FROM t WHERE x = $1 AND y = $2 OR z = $1")]
    public void Parameters_AreWrittenAsPositionalPlaceholders_OutsideLiteralsAndComments(string text, string expected) {
        // Regression: the plan was asked for the text with @p0 as it is, which PostgreSQL refuses, so a statement with
        // a parameter never had its outer side marked.
        PostgreSqlMigrationDatabaseTools.Positional(text).Should().Be(expected);
    }

    [Fact]
    public void AResjunkSortColumnAfterTheResult_IsNotCounted() {
        var plan = Plan(Join("Left", "\"o.id\", \"c.name\"", Scan("Outer", "o", "\"o.id\""), Scan("Outer", "c", "\"c.name\"")));

        PostgreSqlMigrationDatabaseTools.OuterJoinColumns(plan, 1).Should().BeEmpty();
    }
}
