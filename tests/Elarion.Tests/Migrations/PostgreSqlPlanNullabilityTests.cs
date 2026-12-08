using AwesomeAssertions;
using Elarion.Sql.PostgreSql;
using Xunit;

namespace Elarion.Tests.Migrations;

/// <summary>
/// ADR-0178: the nullability of a plan's output columns, on the plan shapes PostgreSQL 18 answers with
/// <c>EXPLAIN (VERBOSE, FORMAT JSON)</c>. A column is non-null only where the plan proves it, and nothing is known where
/// it proves nothing: an expression computed below the root, an alias that is no relation, a member of an append.
/// </summary>
public sealed class PostgreSqlPlanNullabilityTests {
    // billing.invoices: id NOT NULL, note nullable; billing.customers: id and name NOT NULL.
    private static bool? Declared(string schema, string relation, string column) {
        (schema + "." + relation).Should().BeOneOf("billing.invoices", "billing.customers");
        return column is "note" or "email";
    }

    private static bool?[] Columns(string root, int count) {
        return PostgreSqlPlanNullability.Parse($$"""[{ "Plan": {{root}} }]""")!.Columns(count, Declared);
    }

    private static string Scan(string relationship, string relation, string alias, string outputs) {
        return $$"""{ "Node Type": "Seq Scan", "Parent Relationship": "{{relationship}}", "Relation Name": "{{relation}}", "Schema": "billing", "Alias": "{{alias}}", "Output": [{{outputs}}] }""";
    }

    [Fact]
    public void AColumnReadAsItIs_IsAsItsRelationDeclares_AndNullableOnTheInnerSideOfALeftJoin() {
        var plan = $$"""
            { "Node Type": "Hash Join", "Join Type": "Left", "Output": ["c.id", "c.name", "i.id", "i.note"], "Plans": [
              {{Scan("Outer", "customers", "c", "\"c.id\", \"c.name\"")}},
              { "Node Type": "Hash", "Parent Relationship": "Inner", "Plans": [{{Scan("Outer", "invoices", "i", "\"i.id\", \"i.note\"")}}] }
            ] }
            """;

        Columns(plan, 4).Should().Equal(false, false, true, true);
    }

    [Fact]
    public void TheProvenForms_AreKnown_AndAnythingElseIsNot() {
        var plan = $$"""
            { "Node Type": "WindowAgg", "Output": [
                "COALESCE(i.note, ''::text)", "COALESCE(i.note)", "COALESCE(i.note, i.note)", "(i.id)::integer",
                "'open'::text", "NULL::text", "2.5", "true", "row_number() OVER w1", "count(*) OVER (?)",
                "count(*) FILTER (WHERE (i.note IS NULL))", "(count(*))", "(i.id + 1)", "lag(i.id) OVER w1", "count(i.id) + 1",
                "upper(i.note)", "('x'::text)", "((count(*)))::integer"],
              "Plans": [{{Scan("Outer", "invoices", "i", "\"i.id\", \"i.note\"")}}] }
            """;

        Columns(plan, 18).Should().Equal(
            false, true, null, false,
            false, true, false, false, false, false,
            false, null, null, null, null,
            null, null, null);
    }

    [Fact]
    public void AnAggregatesForm_IsKnownOnlyWhereTheRootComputesIt() {
        var plan = $$"""{ "Node Type": "Seq Scan", "Relation Name": "invoices", "Schema": "billing", "Alias": "i", "Output": ["count(i.id)", "i.id"] }""";

        Columns(plan, 2).Should().Equal(null, false);
    }

    [Fact]
    public void AMemberOfAnAppend_ASubquery_AndGroupingSets_AreNotKnown() {
        // SELECT u.id, c.name FROM (SELECT note FROM invoices UNION ALL SELECT name FROM customers) u JOIN customers c ...:
        // the output names the first member's column for every member's.
        var union = $$"""
            { "Node Type": "Hash Join", "Join Type": "Inner", "Output": ["invoices.note", "c.name"], "Plans": [
              { "Node Type": "Append", "Parent Relationship": "Outer", "Plans": [
                {{Scan("Member", "invoices", "invoices", "\"invoices.note\"")}}, {{Scan("Member", "customers", "customers", "\"customers.name\"")}}
              ] },
              { "Node Type": "Hash", "Parent Relationship": "Inner", "Plans": [{{Scan("Outer", "customers", "c", "\"c.name\"")}}] }
            ] }
            """;
        var subquery = $$"""
            { "Node Type": "Subquery Scan", "Alias": "t", "Output": ["t.id"], "Plans": [
              { "Node Type": "Limit", "Parent Relationship": "Subquery", "Output": ["i.id"], "Plans": [{{Scan("Outer", "invoices", "i", "\"i.id\"")}}] }
            ] }
            """;
        var rollup = $$"""
            { "Node Type": "Aggregate", "Output": ["i.id", "count(*)"], "Grouping Sets": [{ "Group Keys": [["i.id"], []] }],
              "Plans": [{{Scan("Outer", "invoices", "i", "\"i.id\"")}}] }
            """;

        Columns(union, 2).Should().Equal(null, false);
        Columns(subquery, 1).Should().ContainSingle().Which.Should().BeNull();
        Columns(rollup, 2).Should().Equal(null, false);
    }

    [Fact]
    public void AnAppendWithoutOutput_AndAResjunkColumn_LeaveTheRestUnknown() {
        var plan = """{ "Node Type": "Append", "Plans": [] }""";

        Columns(plan, 2).Should().HaveCount(2).And.OnlyContain(column => column == null);
        Columns("""{ "Node Type": "Seq Scan", "Relation Name": "invoices", "Schema": "billing", "Alias": "i", "Output": ["i.id"] }""", 2)
            .Should().Equal(false, null);
    }
}
