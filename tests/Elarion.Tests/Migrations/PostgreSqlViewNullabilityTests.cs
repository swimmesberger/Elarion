using AwesomeAssertions;
using Elarion.Migrations;
using Elarion.Sql.PostgreSql;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

namespace Elarion.Tests.Migrations;

/// <summary>
/// ADR-0178: <c>db snapshot</c> derives the nullability of a view's columns from the view's plan, and a described
/// statement's result column that reads a view's column from the statement's plan (Docker-gated PostgreSQL). A column is
/// called non-null only when the plan proves it; what the plan proves nothing about is not known.
/// </summary>
[Trait("Category", "Integration")]
public sealed class PostgreSqlViewNullabilityTests(PostgreSqlMigrationsFixture fixture) : IClassFixture<PostgreSqlMigrationsFixture> {
    private const string Schema =
        """
        CREATE SCHEMA billing;
        CREATE DOMAIN billing.code AS text NOT NULL;
        CREATE TABLE billing.customers (id bigint PRIMARY KEY, name text NOT NULL, email text, code billing.code);
        CREATE TABLE billing.invoices (
          id bigint PRIMARY KEY, customer_id bigint NOT NULL REFERENCES billing.customers, total numeric NOT NULL,
          paid_at timestamptz, note text);

        CREATE VIEW billing.plain AS SELECT id, total, paid_at FROM billing.invoices;
        CREATE VIEW billing.inner_join AS
          SELECT i.id, c.name, c.email FROM billing.invoices i JOIN billing.customers c ON c.id = i.customer_id;
        CREATE VIEW billing.left_join AS
          SELECT c.id, c.name, i.id AS invoice_id, i.total
          FROM billing.customers c LEFT JOIN billing.invoices i ON i.customer_id = c.id;
        CREATE VIEW billing.left_codes AS
          SELECT i.id, c.code FROM billing.invoices i LEFT JOIN billing.customers c ON c.id = i.customer_id;
        CREATE VIEW billing.totals AS
          SELECT customer_id, count(*) AS invoices, count(paid_at) AS paid, sum(total) AS total, max(paid_at) AS last_paid
          FROM billing.invoices GROUP BY customer_id;
        CREATE VIEW billing.expressions AS
          SELECT id, coalesce(note, '') AS note, coalesce(paid_at, NULL) AS paid_at, total + 1 AS plus_one,
                 'open'::text AS state, NULL::text AS nothing, id::int AS small_id
          FROM billing.invoices;
        CREATE VIEW billing.positions AS
          SELECT id, row_number() OVER (ORDER BY id) AS position, lag(total) OVER (ORDER BY id) AS previous
          FROM billing.invoices;
        CREATE VIEW billing.plain_again AS SELECT id, total, paid_at FROM billing.plain;
        CREATE VIEW billing.over_views AS
          SELECT l.id, l.name, l.total, p.paid_at
          FROM billing.left_join l LEFT JOIN billing.plain p ON p.id = l.invoice_id;
        CREATE VIEW billing.everyone AS
          SELECT id, name FROM billing.customers UNION ALL SELECT id, note FROM billing.invoices;
        CREATE VIEW billing.rolled_up AS
          SELECT customer_id, count(*) AS invoices FROM billing.invoices GROUP BY ROLLUP (customer_id);
        CREATE MATERIALIZED VIEW billing.paid AS SELECT id, total, paid_at FROM billing.invoices;
        CREATE VIEW billing.over_paid AS SELECT m.id, m.paid_at FROM billing.paid m;

        CREATE VIEW billing.from_subquery AS
          SELECT c.name, s.invoices, s.total, s.customer_id
          FROM billing.customers c
          JOIN (SELECT customer_id, sum(total) AS total, count(*) AS invoices FROM billing.invoices GROUP BY customer_id) s
            ON s.customer_id = c.id;
        CREATE VIEW billing.left_subquery AS
          SELECT c.id, s.invoices
          FROM billing.customers c
          LEFT JOIN (SELECT customer_id, count(*) AS invoices FROM billing.invoices GROUP BY customer_id) s
            ON s.customer_id = c.id;
        CREATE VIEW billing.over_totals AS
          SELECT c.name, t.invoices, t.customer_id FROM billing.customers c JOIN billing.totals t ON t.customer_id = c.id;
        CREATE VIEW billing.labels AS
          SELECT id, name AS label FROM billing.customers UNION SELECT customer_id, 'invoice' FROM billing.invoices;
        CREATE VIEW billing.notes AS
          SELECT id, name AS label FROM billing.customers UNION SELECT id, note FROM billing.invoices;
        CREATE VIEW billing.unpaid AS
          SELECT id, note FROM billing.invoices EXCEPT SELECT id, name FROM billing.customers;
        CREATE VIEW billing.entries AS
          SELECT c.name, u.amount, u.kind
          FROM billing.customers c
          JOIN (SELECT customer_id, total AS amount, 'invoice'::text AS kind FROM billing.invoices
                UNION ALL SELECT id, NULL::numeric, 'opening' FROM billing.customers) u ON u.customer_id = c.id;
        CREATE VIEW billing.left_entries AS
          SELECT c.id, u.amount, u.kind
          FROM billing.customers c
          LEFT JOIN (SELECT customer_id, total AS amount, 'invoice'::text AS kind FROM billing.invoices
                     UNION ALL SELECT id, 0, 'opening' FROM billing.customers) u ON u.customer_id = c.id;
        CREATE VIEW billing.grouped_union AS
          SELECT c.name, u.n
          FROM billing.customers c
          JOIN (SELECT customer_id, count(*) AS n FROM billing.invoices GROUP BY customer_id
                UNION ALL SELECT id, 0 FROM billing.customers) u ON u.customer_id = c.id;
        CREATE VIEW billing.report AS
          SELECT c.name, s.invoices, s.total, u.kind, u.amount
          FROM billing.customers c
          JOIN (SELECT customer_id, sum(total) AS total, count(*) AS invoices FROM billing.invoices GROUP BY customer_id) s
            ON s.customer_id = c.id
          JOIN (SELECT customer_id, total AS amount, 'invoice'::text AS kind FROM billing.invoices
                UNION ALL SELECT id, NULL::numeric, 'opening' FROM billing.customers) u ON u.customer_id = c.id;
        CREATE MATERIALIZED VIEW billing.counted AS
          SELECT c.name, s.n
          FROM billing.customers c
          JOIN (SELECT customer_id, count(*) AS n FROM billing.invoices GROUP BY customer_id) s ON s.customer_id = c.id;
        """;

    private static CancellationToken TestToken => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Describe_DerivesEachViewColumnsNullability_FromTheViewsPlan() {
        var tools = await ToolsAsync();

        var schema = await tools.DescribeAsync(new SchemaDescribeOptions(), TestToken);

        // A NOT NULL column through a plain view, and through a view over it, stays non-null; a nullable one stays nullable.
        Columns(schema, "plain").Should().Equal(("id", false), ("total", false), ("paid_at", true));
        Columns(schema, "plain_again").Should().Equal(("id", false), ("total", false), ("paid_at", true));
        Columns(schema, "inner_join").Should().Equal(("id", false), ("name", false), ("email", true));
        // The inner side of a left join can be NULL whatever its table declares, a NOT NULL domain among it.
        Columns(schema, "left_join").Should().Equal(("id", false), ("name", false), ("invoice_id", true), ("total", true));
        Columns(schema, "left_codes").Should().Equal(("id", false), ("code", true));
        Columns(schema, "over_views").Should().Equal(("id", false), ("name", false), ("total", true), ("paid_at", true));
        // A grouping column and a count cannot be NULL; another aggregate is not known.
        Columns(schema, "totals").Should().Equal(
            ("customer_id", false), ("invoices", false), ("paid", false), ("total", null), ("last_paid", null));
        // COALESCE with an argument that cannot be NULL, a literal and a cast of a non-null column cannot be NULL; NULL
        // can; a COALESCE without such an argument and another expression are not known.
        Columns(schema, "expressions").Should().Equal(
            ("id", false), ("note", false), ("paid_at", true), ("plus_one", null), ("state", false), ("nothing", true),
            ("small_id", false));
        Columns(schema, "positions").Should().Equal(("id", false), ("position", false), ("previous", null));
        // A UNION ALL's column is non-null when it is in every member and can be NULL when it can in one (ADR-0183); a
        // rollup nulls its grouping column: not known.
        Columns(schema, "everyone").Should().Equal(("id", false), ("name", true));
        Columns(schema, "rolled_up").Should().Equal(("customer_id", null), ("invoices", false));
        // A materialized view from its definition, and a view over it from its derivation.
        Columns(schema, "paid").Should().Equal(("id", false), ("total", false), ("paid_at", true));
        Columns(schema, "over_paid").Should().Equal(("id", false), ("paid_at", true));
        // ADR-0183: a subquery in FROM is followed to its own output, by its column names; on the nullable side of an
        // outer join its columns can be NULL. A view the planner keeps as a subquery is followed the same way.
        Columns(schema, "from_subquery").Should().Equal(
            ("name", false), ("invoices", false), ("total", null), ("customer_id", false));
        Columns(schema, "left_subquery").Should().Equal(("id", false), ("invoices", true));
        Columns(schema, "over_totals").Should().Equal(("name", false), ("invoices", false), ("customer_id", false));
        // A UNION, as a UNION ALL; EXCEPT never claims a column can be NULL.
        Columns(schema, "labels").Should().Equal(("id", false), ("label", false));
        Columns(schema, "notes").Should().Equal(("id", false), ("label", true));
        Columns(schema, "unpaid").Should().Equal(("id", false), ("note", null));
        // A UNION ALL in a join, its members' literals and NULL among it, and on the nullable side of an outer join.
        Columns(schema, "entries").Should().Equal(("name", false), ("amount", true), ("kind", false));
        Columns(schema, "left_entries").Should().Equal(("id", false), ("amount", true), ("kind", true));
        Columns(schema, "grouped_union").Should().Equal(("name", false), ("n", false));
        Columns(schema, "counted").Should().Equal(("name", false), ("n", false));
        // The example of the SQL mapping page: a grouped subquery and a UNION ALL in one view.
        Columns(schema, "report").Should().Equal(
            ("name", false), ("invoices", false), ("total", null), ("kind", false), ("amount", true));
        // A table's columns are as it declares them.

        schema.FindTable("billing.customers")!.Columns.Should().OnlyContain(c => !c.NullabilityUnknown);

        // The snapshot keeps what was derived, and leaves 'nullable' out where nothing was.
        var read = SchemaSnapshot.Parse(schema.ToJson());
        Columns(read, "totals").Should().Equal(Columns(schema, "totals"));
        Columns(read, "expressions").Should().Equal(Columns(schema, "expressions"));
        Columns(read, "from_subquery").Should().Equal(Columns(schema, "from_subquery"));
        Columns(read, "entries").Should().Equal(Columns(schema, "entries"));
    }

    [Fact]
    public async Task DescribeStatements_GivesAResultColumnThatReadsAView_TheNullabilityTheStatementsPlanProves() {
        var tools = await ToolsAsync();
        const string leftJoin = "SELECT name, invoice_id, total FROM billing.left_join WHERE id = @p0";
        const string totals = "SELECT * FROM billing.totals";
        const string someTotals = "SELECT customer_id, invoices FROM billing.totals";
        const string distinct = "SELECT x.total FROM (SELECT DISTINCT total FROM billing.left_join) x";
        const string plain = "SELECT p.id, p.paid_at FROM billing.plain p";
        const string joinedLiteral =
            "SELECT c.id, e.state FROM billing.customers c LEFT JOIN billing.expressions e ON e.id = c.id";
        const string joinedCount =
            "SELECT c.id, t.invoices FROM billing.customers c LEFT JOIN billing.totals t ON t.customer_id = c.id";
        var statements = (await tools.DescribeStatementsAsync(
                [leftJoin, totals, someTotals, distinct, plain, joinedLiteral, joinedCount], TestToken))!
            .ToDictionary(s => s.Text);
        Nullability(statements[leftJoin]).Should().Equal(
            ("name", false, "billing.left_join"), ("invoice_id", true, "billing.left_join"), ("total", true, "billing.left_join"));
        Nullability(statements[totals]).Should().Equal(
            ("customer_id", false, "billing.totals"), ("invoices", false, "billing.totals"), ("paid", false, "billing.totals"),
            ("total", null, "billing.totals"), ("last_paid", null, "billing.totals"));
        // The planner keeps the view's grouping as a subquery when the statement reads some of its columns: the plan proves
        // nothing about them, and a column the view proves non-null is not called so.
        Nullability(statements[someTotals]).Should().Equal(
            ("customer_id", null, "billing.totals"), ("invoices", null, "billing.totals"));
        // A column the view says can be NULL stays nullable where the statement's plan proves nothing.
        Nullability(statements[distinct]).Should().Equal(("total", true, "billing.left_join"));
        Nullability(statements[plain]).Should().Equal(("id", false, "billing.plain"), ("paid_at", true, "billing.plain"));
        // A column the view proves non-null is NULL for a customer without a match: the statement's own plan decides, and
        // follows the view's literal up through the join's nullable side (ADR-0183).
        Nullability(statements[joinedLiteral]).Should().Equal(
            ("id", false, "billing.customers"), ("state", true, "billing.expressions"));
        Nullability(statements[joinedCount]).Should().Equal(
            ("id", false, "billing.customers"), ("invoices", true, "billing.totals"));
    }

    private async Task<IMigrationDatabaseTools> ToolsAsync() {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);
        var connectionString = await fixture.CreateDatabaseAsync(TestToken);
        await using (var connection = new NpgsqlConnection(connectionString)) {
            await connection.OpenAsync(TestToken);
            await using var command = new NpgsqlCommand(Schema, connection);
            await command.ExecuteNonQueryAsync(TestToken);
        }

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddElarionPostgreSql(connectionString);
        var provider = services.BuildServiceProvider();
        TestContext.Current.CancellationToken.Register(() => provider.Dispose());
        return provider.GetRequiredService<IMigrationDatabaseTools>();
    }

    // Each column of the view with its nullability: null where it is not known.
    private static IEnumerable<(string Name, bool? Nullable)> Columns(SchemaSnapshot schema, string view) {
        var table = schema.FindTable("billing." + view)!;
        table.Kind.Should().Be(SchemaTableKind.View);
        return table.Columns.Select(c => (c.Name, c.NullabilityUnknown ? null : (bool?)c.Nullable));
    }

    private static IEnumerable<(string Name, bool? Nullable, string? Table)> Nullability(SchemaStatement statement) {
        statement.Error.Should().BeNull();
        return statement.Columns.Select(c => (c.Name, c.Nullable, c.Table));
    }
}
