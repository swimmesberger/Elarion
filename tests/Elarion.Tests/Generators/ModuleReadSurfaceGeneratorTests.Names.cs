using System.Globalization;
using AwesomeAssertions;
using Microsoft.CodeAnalysis;
using Xunit;

namespace Elarion.Tests.Generators;

/// <summary>
/// The names the read scan resolves beyond <c>schema.name</c> after a reading or writing keyword (ADR-0182): a name
/// without a schema, resolved as the application's connection would resolve it against the schema snapshot, and
/// reported ambiguous (<c>ELMOD030</c>) where the snapshot cannot tell; <c>COPY</c> and the target of a trigger; and a
/// name the code builds at run time, of which no read is reported (<c>ELMOD035</c> says the build could not read it).
/// </summary>
public sealed partial class ModuleReadSurfaceGeneratorTests {
    private const string AnalyticsScript = "/proj/Analytics/Migrations/V1__analytics.sql";

    // A PostgreSQL schema snapshot listing the relations, schema.name each, with the application's schema.
    private static InMemoryText Snapshot(string defaultSchema, params string[] relations) {
        var tables = string.Join(",", relations.Select(relation => {
            var dot = relation.IndexOf('.', StringComparison.Ordinal);
            return $$"""{ "schema": "{{relation[..dot]}}", "name": "{{relation[(dot + 1)..]}}", "columns": [] }""";
        }));
        return new InMemoryText("/proj/elarion-sql-schema.json",
            $$"""{ "format": 2, "provider": "postgresql", "defaultSchema": "{{defaultSchema}}", "tables": [{{tables}}] }""");
    }

    private static InMemoryText BillingSnapshot =>
        Snapshot("public", "billing.invoices", "billing.payments", "analytics.totals", "public.settings");

    // --- A name without a schema ------------------------------------------------------------------------------------

    [Theory]
    [InlineData("\"SELECT * FROM payments\"", "ELMOD020", "reads 'billing.payments'")]
    [InlineData("\"select p.id from payments p join invoices i on i.id = p.invoice_id\"", "ELMOD020", "reads 'billing.payments'")]
    [InlineData("\"SELECT * FROM invoices, payments WHERE payments.id = 1\"", "ELMOD020", "reads 'billing.payments'")]
    [InlineData("\"SELECT * FROM \\\"payments\\\"\"", "ELMOD020", "reads 'billing.payments'")]
    [InlineData("$\"SELECT * FROM payments WHERE id = {1}\"", "ELMOD020", "reads 'billing.payments'")]
    [InlineData("\"UPDATE payments SET paid = true\"", "ELMOD021", "writes 'billing.payments'")]
    [InlineData("\"UPDATE payments p SET paid = true\"", "ELMOD021", "writes 'billing.payments'")]
    [InlineData("\"INSERT INTO payments (id) VALUES (1)\"", "ELMOD021", "writes 'billing.payments'")]
    [InlineData("\"DELETE FROM payments WHERE id = 1\"", "ELMOD021", "writes 'billing.payments'")]
    [InlineData("\"TRUNCATE payments\"", "ELMOD021", "writes 'billing.payments'")]
    public void ANameWithoutASchema_IsResolvedLikeTheApplicationsConnection(string expression, string id, string message) {
        var run = RunLocal(Analytics(expression), BillingSnapshot);

        var diagnostic = run.Diagnostics.Should().ContainSingle().Subject;
        diagnostic.Id.Should().Be(id);
        diagnostic.GetMessage(CultureInfo.InvariantCulture).Should().Contain("Module 'Analytics' " + message);
    }

    [Theory]
    // The application's schema holds the name: PostgreSQL resolves it there, whatever else has one.
    [InlineData("\"SELECT * FROM settings\"")]
    // The module's own relation, a published one, and one the snapshot does not list.
    [InlineData("\"SELECT * FROM totals\"")]
    [InlineData("\"SELECT * FROM invoices\"")]
    [InlineData("\"SELECT * FROM receipts\"")]
    // A common table expression, a function, an alias: no relation of a schema.
    [InlineData("\"WITH payments AS (SELECT 1) SELECT * FROM payments\"")]
    [InlineData("\"WITH RECURSIVE payments(id) AS (SELECT 1) SELECT * FROM invoices JOIN payments ON true\"")]
    [InlineData("\"SELECT * FROM payments($1)\"")]
    [InlineData("\"SELECT * FROM unnest($1) AS payments\"")]
    [InlineData("\"SELECT payments.id FROM analytics.totals payments\"")]
    // Prose that starts like SQL but does not read like a statement.
    [InlineData("\"Update payments for the customer\"")]
    [InlineData("\"Select the rows from payments that match\"")]
    [InlineData("\"Insert into payments failed\"")]
    [InlineData("\"Delete from payments: {0} rows\"")]
    // A keyword where a name would be, and a role after REVOKE … FROM.
    [InlineData("\"SELECT * FROM invoices i JOIN LATERAL (SELECT 1) payments ON true\"")]
    [InlineData("\"REVOKE SELECT ON analytics.totals FROM payments\"")]
    public void ANameWithoutASchema_ThatIsNoOtherModulesRelation_IsNotReported(string expression) {
        var snapshot = Snapshot("public", "billing.invoices", "billing.payments", "analytics.totals", "public.settings",
            "billing.settings");

        RunLocal(Analytics(expression), snapshot).Diagnostics.Should().BeEmpty();
    }

    [Theory]
    [InlineData("\"SET search_path TO analytics, public; SELECT * FROM payments\"", null)]
    [InlineData("\"SELECT set_config('search_path', 'analytics', true); SELECT * FROM payments\"", null)]
    [InlineData("\"SET LOCAL search_path = billing; SELECT * FROM payments\"", "ELMOD020")]
    [InlineData("\"SET search_path = billing; RESET search_path; SELECT * FROM payments\"", "ELMOD030")]
    public void ASearchPathTheTextSets_DecidesFirst(string expression, string? id) {
        var run = RunLocal(Analytics(expression), Snapshot("public", "billing.payments", "analytics.payments"));

        run.Diagnostics.Select(d => d.Id).Should().BeEquivalentTo(id is null ? [] : [id]);
    }

    [Fact]
    public void ANameWithoutASchema_IsNotResolved_WithoutASnapshot() {
        RunLocal(Analytics("\"SELECT * FROM payments\"")).Diagnostics.Should().BeEmpty();
    }

    [Fact]
    public void ANameWithoutASchema_ResolvesInTheApplicationsOwnSchema_First() {
        var snapshot = Snapshot("app", "app.payments", "billing.payments");

        RunLocal(Analytics("\"SELECT * FROM payments\""), snapshot).Diagnostics.Should().BeEmpty();
    }

    [Fact]
    public void ANameWithoutASchema_InARecordAndAMigrationScript_IsResolvedToo() {
        var run = RunLocal(Usings + Billing +
                           """
                           namespace Acme.Analytics {
                               [AppModule("Analytics", Schema = "analytics")]
                               public static partial class AnalyticsModule { }

                               [Elarion.Sql.SqlRecord("payments")]
                               public sealed partial record PaymentRow(long Id);
                           }
                           """,
            BillingSnapshot,
            new InMemoryText(AnalyticsScript,
                "CREATE VIEW analytics.paid AS\n  SELECT * FROM payments WHERE paid;\nINSERT INTO payments (id) VALUES (1);"));

        // The record's read is reported where it is; the script's read of the same relation is the same report.
        run.Diagnostics.Select(d => d.Id).Should().BeEquivalentTo(["ELMOD020", "ELMOD021"]);
        run.Diagnostics.Single(d => d.Id == "ELMOD020").Location.GetLineSpan().Path.Should().NotBe(AnalyticsScript);
        var write = run.Diagnostics.Single(d => d.Id == "ELMOD021").Location.GetLineSpan();
        write.Path.Should().Be(AnalyticsScript);
        write.StartLinePosition.Line.Should().Be(2);
        run.Manifest.Should().Contain("\"Elarion.Manifest.Reads.v1\", \"9:Analytics16:billing.payments1:R1:C7:Billing0:\"",
            "a resolved name is recorded with its schema, for the host's build");
    }

    [Fact]
    public void ANameSeveralSchemasHold_IsReportedAmbiguous_WhenOneIsAnotherModules() {
        var run = RunLocal(Analytics("\"SELECT * FROM payments\""),
            Snapshot("public", "billing.payments", "analytics.payments"));

        var diagnostic = run.Diagnostics.Should().ContainSingle().Subject;
        diagnostic.Id.Should().Be("ELMOD030");
        diagnostic.Severity.Should().Be(DiagnosticSeverity.Warning);
        diagnostic.GetMessage(CultureInfo.InvariantCulture).Should()
            .Contain("Module 'Analytics' names 'payments' without a schema")
            .And.Contain("the schemas 'analytics', 'billing' each hold a relation 'payments'");
        run.Manifest.Should().NotContain("payments", "an ambiguous name is attributed to no module");
    }

    [Fact]
    public void ANameSeveralSchemasNoModuleOwnsHold_IsNotReported() {
        RunLocal(Analytics("\"SELECT * FROM payments\""), Snapshot("public", "reporting.payments", "archive.payments"))
            .Diagnostics.Should().BeEmpty();
    }

    // --- COPY and triggers ------------------------------------------------------------------------------------------

    [Theory]
    [InlineData("\"COPY billing.payments FROM STDIN (FORMAT BINARY)\"", "ELMOD021")]
    [InlineData("\"COPY billing.invoices (id, total) FROM STDIN\"", "ELMOD021")]
    [InlineData("\"COPY billing.payments TO STDOUT (FORMAT CSV)\"", "ELMOD020")]
    [InlineData("\"COPY (SELECT * FROM billing.payments) TO STDOUT\"", "ELMOD020")]
    public void Copy_ReadsOrWritesTheRelationItNames(string expression, string id) {
        RunLocal(Analytics(expression)).Diagnostics.Should().ContainSingle().Which.Id.Should().Be(id);
    }

    [Theory]
    [InlineData("\"COPY billing.invoices TO STDOUT\"")]
    [InlineData("\"COPY analytics.totals FROM STDIN\"")]
    [InlineData("\"Copy the totals from billing to the archive\"")]
    public void Copy_OfAPublishedOrOwnRelation_IsAllowed(string expression) {
        RunLocal(Analytics(expression)).Diagnostics.Should().BeEmpty();
    }

    [Theory]
    [InlineData("CREATE TRIGGER audit AFTER INSERT OR UPDATE ON billing.invoices\n  FOR EACH ROW EXECUTE FUNCTION analytics.audit();")]
    [InlineData("CREATE OR REPLACE CONSTRAINT TRIGGER audit AFTER DELETE ON billing.invoices\n  FOR EACH ROW EXECUTE FUNCTION analytics.audit();")]
    [InlineData("DROP TRIGGER IF EXISTS audit ON billing.invoices;")]
    [InlineData("COPY billing.invoices FROM '/tmp/invoices.csv' WITH (FORMAT csv);")]
    [InlineData("CREATE FUNCTION analytics.audit() RETURNS trigger LANGUAGE plpgsql AS $$\nBEGIN\n  INSERT INTO billing.invoices (id) VALUES (NEW.id);\n  RETURN NEW;\nEND $$;")]
    [InlineData("CREATE FUNCTION analytics.audit() RETURNS trigger LANGUAGE plpgsql AS '\nBEGIN\n  UPDATE billing.invoices SET seen = ''yes'';\n  RETURN NEW;\nEND';")]
    [InlineData("DO LANGUAGE plpgsql '\nBEGIN DELETE FROM billing.invoices; END';")]
    public void AMigrationScript_ThatHooksOrWritesAnotherModulesTable_IsReported(string script) {
        var run = RunLocal(Analytics("\"SELECT 1\""), new InMemoryText(AnalyticsScript, script));

        var diagnostic = run.Diagnostics.Should().ContainSingle().Subject;
        diagnostic.Id.Should().Be("ELMOD021");
        diagnostic.GetMessage(CultureInfo.InvariantCulture).Should().Contain("Module 'Analytics' writes 'billing.invoices'");
        diagnostic.Location.SourceSpan.Length.Should().Be("billing.invoices".Length, "it points at the name");
    }

    [Fact]
    public void AMigrationScript_ThatTriggersOnItsOwnTable_AndReadsASurface_IsAllowed() {
        const string script =
            """
            CREATE FUNCTION analytics.recount() RETURNS trigger LANGUAGE plpgsql AS $$
            BEGIN
              UPDATE analytics.totals SET invoices = (SELECT count(*) FROM billing.invoices);
              RETURN NULL;
            END $$;
            CREATE TRIGGER recount BEFORE UPDATE OR TRUNCATE ON analytics.totals
              FOR EACH STATEMENT EXECUTE FUNCTION analytics.recount();
            """;

        RunLocal(Analytics("\"SELECT 1\""), new InMemoryText(AnalyticsScript, script)).Diagnostics.Should().BeEmpty();
    }

    // --- Names built at run time ------------------------------------------------------------------------------------

    [Theory]
    [InlineData("$\"SELECT * FROM billing.{Schema}\"")]
    [InlineData("\"SELECT * FROM billing.\" + Schema")]
    [InlineData("$\"SELECT * FROM billing.payments_{Schema}\"")]
    [InlineData("\"SELECT * FROM billing.payments_\" + Schema")]
    [InlineData("$\"SELECT * FROM {Schema}payments\"")]
    [InlineData("$\"SELECT * FROM payments{Schema}\"")]
    [InlineData("$\"SELECT * FROM {Schema}\"")]
    [InlineData("string.Format(\"SELECT * FROM billing.{0}\", Schema)")]
    [InlineData("string.Format(\"SELECT * FROM payments{0}\", Schema)")]
    public void ANameTheCodeBuildsAtRunTime_IsNotReported(string expression) {
        // Not as a read of the part the text holds; ELMOD035 says the build could not read the name (spec 0089).
        RunLocal(Analytics(expression), BillingSnapshot).Diagnostics.Select(d => d.Id).Should().Equal("ELMOD035");
    }

    [Fact]
    public void DynamicSqlInAMigrationScript_IsNotReported() {
        const string script =
            """
            DO $$
            DECLARE t text := 'payments';
            BEGIN
              EXECUTE format('DELETE FROM billing.%I', t);
              EXECUTE 'DELETE FROM billing.' || t;
            END $$;
            """;

        RunLocal(Analytics("\"SELECT 1\""), BillingSnapshot, new InMemoryText(AnalyticsScript, script))
            .Diagnostics.Should().BeEmpty();
    }
}
