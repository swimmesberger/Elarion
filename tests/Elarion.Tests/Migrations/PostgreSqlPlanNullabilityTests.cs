using AwesomeAssertions;
using Elarion.Sql.PostgreSql;
using Xunit;

namespace Elarion.Tests.Migrations;

/// <summary>
/// ADR-0178, ADR-0183: the nullability of a plan's output columns, on the plan shapes PostgreSQL answers with
/// <c>EXPLAIN (VERBOSE, FORMAT JSON)</c>. A column is non-null only where the plan proves it, through joins, appends and
/// named subqueries, and nothing is known where it proves nothing.
/// </summary>
public sealed class PostgreSqlPlanNullabilityTests {
    // billing.invoices: id NOT NULL, note nullable; billing.customers: id and name NOT NULL.
    private static bool? Declared(string schema, string relation, string column) {
        (schema + "." + relation).Should().BeOneOf("billing.invoices", "billing.customers");
        return column is "note" or "email";
    }

    private static bool?[] Columns(string root, int count,
        IReadOnlyDictionary<string, IReadOnlyList<IReadOnlyList<string>>>? subqueries = null) {
        return PostgreSqlPlanNullability.Parse($$"""[{ "Plan": {{root}} }]""", subqueries)!.Columns(count, Declared);
    }

    private static Dictionary<string, IReadOnlyList<IReadOnlyList<string>>> Subqueries(
        params (string Alias, string[] Columns)[] subqueries) {
        return subqueries.GroupBy(s => s.Alias).ToDictionary(g => g.Key,
            g => (IReadOnlyList<IReadOnlyList<string>>)[.. g.Select(s => (IReadOnlyList<string>)s.Columns)]);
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
    public void AnAppendsColumn_IsNonNullOnlyWhenItIsInEveryMember() {
        // SELECT id, name, name FROM customers UNION ALL SELECT id, upper(note), note FROM invoices: the root append has
        // no output, its members are positional.
        var unionAll = $$"""
            { "Node Type": "Append", "Plans": [
              {{Scan("Member", "customers", "customers", "\"customers.id\", \"customers.name\", \"customers.name\"")}},
              {{Scan("Member", "invoices", "invoices", "\"invoices.id\", \"upper(invoices.note)\", \"invoices.note\"")}}
            ] }
            """;
        // SELECT id, name FROM customers UNION SELECT id, note FROM invoices ORDER BY 1: the parent of the merge append
        // names the first member's columns for every member's.
        var union = $$"""
            { "Node Type": "Unique", "Output": ["customers.id", "customers.name"], "Plans": [
              { "Node Type": "Merge Append", "Parent Relationship": "Outer", "Plans": [
                { "Node Type": "Sort", "Parent Relationship": "Member", "Output": ["customers.id", "customers.name"], "Plans": [
                  {{Scan("Outer", "customers", "customers", "\"customers.id\", \"customers.name\"")}}] },
                { "Node Type": "Sort", "Parent Relationship": "Member", "Output": ["invoices.id", "invoices.note"], "Plans": [
                  {{Scan("Outer", "invoices", "invoices", "\"invoices.id\", \"invoices.note\"")}}] }
              ] }
            ] }
            """;
        // A UNION ALL subquery the planner flattened into a join: the append sits under the join.
        var joined = $$"""
            { "Node Type": "Hash Join", "Join Type": "Inner", "Output": ["invoices.note", "c.name"], "Plans": [
              { "Node Type": "Append", "Parent Relationship": "Outer", "Plans": [
                {{Scan("Member", "invoices", "invoices", "\"invoices.note\"")}}, {{Scan("Member", "customers", "customers", "\"customers.name\"")}}
              ] },
              { "Node Type": "Hash", "Parent Relationship": "Inner", "Plans": [{{Scan("Outer", "customers", "c", "\"c.name\"")}}] }
            ] }
            """;

        Columns(unionAll, 3).Should().Equal(false, null, true);
        Columns(union, 2).Should().Equal(false, true);
        Columns(joined, 2).Should().Equal(true, false);
    }

    [Fact]
    public void AnExpressionPassedUpTwice_AndACastOverAnAppend_AreFollowed() {
        // SELECT c.name, u.kind, u.amount FROM customers c JOIN (SELECT customer_id, id AS amount, 'invoice'::text AS kind
        // FROM invoices UNION ALL SELECT id, NULL::numeric, 'opening' FROM customers) u ...: each join writes the member's
        // literal in the same parentheses, and the join over the append computes the cast of the members' column.
        var plan = $$"""
            { "Node Type": "Hash Join", "Join Type": "Inner", "Output": ["c.name", "('invoice'::text)", "((\"*SELECT* 1\".amount)::numeric)"], "Plans": [
              { "Node Type": "Hash Join", "Join Type": "Inner", "Parent Relationship": "Outer",
                "Output": ["c.name", "('invoice'::text)", "((\"*SELECT* 1\".amount)::numeric)"], "Plans": [
                { "Node Type": "Append", "Parent Relationship": "Outer", "Plans": [
                  { "Node Type": "Subquery Scan", "Parent Relationship": "Member", "Alias": "*SELECT* 1",
                    "Output": ["\"*SELECT* 1\".customer_id", "\"*SELECT* 1\".amount", "'invoice'::text"], "Plans": [
                    {{Scan("Subquery", "invoices", "invoices", "\"invoices.customer_id\", \"invoices.id\", \"'invoice'::text\"")}}] },
                  {{Scan("Member", "customers", "customers", "\"customers.id\", \"NULL::numeric\", \"'opening'::text\"")}}
                ] },
                { "Node Type": "Hash", "Parent Relationship": "Inner", "Output": ["c.name"], "Plans": [
                  {{Scan("Outer", "customers", "c", "\"c.name\"")}}] }
              ] },
              { "Node Type": "Hash", "Parent Relationship": "Inner", "Output": ["c.id"], "Plans": [
                {{Scan("Outer", "customers", "c", "\"c.id\"")}}] }
            ] }
            """;

        Columns(plan, 3, Subqueries(("*SELECT* 1", ["customer_id", "amount", "kind"]))).Should().Equal(false, false, true);
    }

    [Fact]
    public void ASetOpsColumn_IsNeverClaimedNullable() {
        // SELECT note, id FROM invoices EXCEPT SELECT name, id FROM customers: the rows come from the first side only.
        var except = $$"""
            { "Node Type": "SetOp", "Command": "Except", "Output": ["\"*SELECT* 1\".note", "\"*SELECT* 1\".id", "(0)"], "Plans": [
              { "Node Type": "Append", "Parent Relationship": "Outer", "Plans": [
                { "Node Type": "Subquery Scan", "Parent Relationship": "Member", "Alias": "*SELECT* 1",
                  "Output": ["\"*SELECT* 1\".note", "\"*SELECT* 1\".id", "0"], "Plans": [
                  {{Scan("Subquery", "invoices", "invoices", "\"invoices.note\", \"invoices.id\"")}}] },
                { "Node Type": "Subquery Scan", "Parent Relationship": "Member", "Alias": "*SELECT* 2",
                  "Output": ["\"*SELECT* 2\".name", "\"*SELECT* 2\".id", "1"], "Plans": [
                  {{Scan("Subquery", "customers", "customers", "\"customers.name\", \"customers.id\"")}}] }
              ] }
            ] }
            """;

        Columns(except, 2, Subqueries(("*SELECT* 1", ["note", "id"]), ("*SELECT* 2", ["name", "id"]))).Should().Equal(null, false);
    }

    [Fact]
    public void ASubquerysColumn_IsReadOffItsOutputAtThePositionItsNameHas() {
        // SELECT c.id, s.n, s.total, s.customer_id FROM customers c JOIN (SELECT customer_id, sum(amount) AS total,
        // count(*) AS n FROM invoices GROUP BY customer_id) s ON ...: the subquery scan writes its columns in the
        // parent's order, the subquery outputs them in its own.
        string Join(string type, string alias) => $$"""
            { "Node Type": "Hash Join", "Join Type": "{{type}}", "Output": ["c.id", "{{alias}}.n", "{{alias}}.total", "{{alias}}.customer_id"], "Plans": [
              {{Scan("Outer", "customers", "c", "\"c.id\", \"c.name\"")}},
              { "Node Type": "Hash", "Parent Relationship": "Inner", "Output": ["{{alias}}.n", "{{alias}}.total", "{{alias}}.customer_id"], "Plans": [
                { "Node Type": "Subquery Scan", "Parent Relationship": "Outer", "Alias": "{{alias}}",
                  "Output": ["{{alias}}.n", "{{alias}}.total", "{{alias}}.customer_id"], "Plans": [
                  { "Node Type": "Aggregate", "Strategy": "Hashed", "Parent Relationship": "Subquery",
                    "Output": ["invoices.customer_id", "sum(invoices.amount)", "count(*)"], "Plans": [
                    {{Scan("Outer", "invoices", "invoices", "\"invoices.customer_id\", \"invoices.amount\"")}}] }
                ] }
              ] }
            ] }
            """;
        var named = Subqueries(("s", ["customer_id", "total", "n"]));

        Columns(Join("Inner", "s"), 4, named).Should().Equal(false, false, null, false);
        // EXPLAIN gives an alias two entries share a suffix: s_1 is looked up as s too.
        Columns(Join("Inner", "s_1"), 4, named).Should().Equal(false, false, null, false);
        Columns(Join("Left", "s"), 4, named).Should().Equal(false, true, true, true);
        // Unnamed, or named twice with different columns: not known.
        Columns(Join("Inner", "s"), 4).Should().Equal(false, null, null, null);
        Columns(Join("Inner", "s"), 4, Subqueries(("s", ["customer_id", "total", "n"]), ("s", ["n", "total", "customer_id"])))
            .Should().Equal(false, null, null, null);
    }

    [Fact]
    public void GroupingSets_AndACustomScan_AreNotKnown() {
        var rollup = $$"""
            { "Node Type": "Aggregate", "Output": ["i.id", "count(*)"], "Grouping Sets": [{ "Group Keys": [["i.id"], []] }],
              "Plans": [{{Scan("Outer", "invoices", "i", "\"i.id\"")}}] }
            """;
        var custom = $$"""
            { "Node Type": "Custom Scan", "Custom Plan Provider": "ChunkAppend", "Alias": "i", "Output": ["i.id"],
              "Plans": [{{Scan("Member", "invoices", "i", "\"i.id\"")}}] }
            """;

        Columns(rollup, 2).Should().Equal(null, false);
        Columns(custom, 1).Should().ContainSingle().Which.Should().BeNull();
    }

    [Fact]
    public void ARulesTree_NamesTheColumnsOfEachEntry() {
        var tree = """({QUERY :rtable ({RANGETBLENTRY :alias {ALIAS :aliasname x\ y :colnames <>} :eref {ALIAS :aliasname x\ y :colnames ("My\ Id" "a"b" "\(p\)")} :rtekind 1} {RANGETBLENTRY :eref {ALIAS :aliasname customers :colnames ("id" "name")}} {RANGETBLENTRY :eref {ALIAS :aliasname e :colnames <>}}))""";

        var entries = PostgreSqlRuleAliases.Read(tree).ToList();

        entries.Select(e => e.Alias).Should().Equal("x y", "customers", "e");
        entries[0].Columns.Should().Equal("My Id", "a\"b", "(p)");
        entries[1].Columns.Should().Equal("id", "name");
        entries[2].Columns.Should().BeEmpty();
    }

    [Fact]
    public void AnAppendWithoutOutput_AndAResjunkColumn_LeaveTheRestUnknown() {
        var plan = """{ "Node Type": "Append", "Plans": [] }""";

        Columns(plan, 2).Should().HaveCount(2).And.OnlyContain(column => column == null);
        Columns("""{ "Node Type": "Seq Scan", "Relation Name": "invoices", "Schema": "billing", "Alias": "i", "Output": ["i.id"] }""", 2)
            .Should().Equal(false, null);
    }
}
