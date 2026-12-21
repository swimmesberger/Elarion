using System.Collections.Immutable;
using System.Globalization;
using AwesomeAssertions;
using Elarion.Generators;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Text;
using Xunit;

namespace Elarion.Tests.Generators;

/// <summary>
/// Read surfaces and optional sources (ADR-0171) as the generators build them: the relations a module publishes, the
/// reads and writes of other modules' relations found in its SQL text, the checks of one assembly's build
/// (<c>ELMOD020</c>-<c>ELMOD023</c>, <c>ELMOD026</c>) and of the host's (<c>ELMOD024</c>, <c>ELMOD025</c>,
/// <c>ELMOD027</c>), the read dependencies the bootstrapper derives into the module order, the migration streams and the
/// composition description, and the optional-source gate the handler pipeline gets.
/// </summary>
public sealed partial class ModuleReadSurfaceGeneratorTests {
    private const string Usings =
        """
        using System.Threading;
        using System.Threading.Tasks;
        using Elarion.Abstractions;
        using Elarion.Abstractions.Modules;

        """;

    private const string Billing =
        """

        namespace Acme.Billing {
            [AppModule("Billing", Schema = "billing")]
            [ReadSurface("billing.invoices")]
            public static partial class BillingModule { }
        }

        """;

    private const string Payroll =
        """

        namespace Acme.Payroll {
            [AppModule("Payroll", Schema = "payroll")]
            [ReadSurface("payroll.earnings")]
            public static partial class PayrollModule { }
        }

        """;

    // A module of the same compilation that names its SQL in a constant; the expression is C# source.
    private static string Analytics(string expression) {
        return Usings + Billing +
               "namespace Acme.Analytics {\n" +
               "    [AppModule(\"Analytics\", Schema = \"analytics\")]\n" +
               "    public static partial class AnalyticsModule { }\n\n" +
               "    internal sealed class Queries {\n" +
               "        private const string Schema = \"billing\";\n" +
               "        public static readonly string Sql = " + expression + ";\n" +
               "    }\n" +
               "}\n";
    }

    // --- ELMOD020: a read of a private relation, and the SQL text the scanner reads ---------------------------------

    [Theory]
    [InlineData("\"SELECT * FROM billing.payments\"")]
    [InlineData("@\"SELECT *\nFROM billing.payments WHERE id = 1\"")]
    [InlineData("\"\"\"\n            SELECT *\n            FROM billing.payments\n            \"\"\"")]
    [InlineData("$\"SELECT * FROM billing.payments WHERE id = {1}\"")]
    [InlineData("\"SELECT * \" + \"FROM \" + \"billing.payments\"")]
    [InlineData("\"select * from BILLING.PAYMENTS\"")]
    [InlineData("\"SELECT * FROM \\\"billing\\\".\\\"payments\\\"\"")]
    [InlineData("\"SELECT * FROM billing.invoices i JOIN billing.payments p ON p.invoice_id = i.id\"")]
    [InlineData("\"SELECT * FROM billing.invoices i, billing.payments p\"")]
    [InlineData("\"SELECT * FROM ONLY billing.payments\"")]
    [InlineData("\"MERGE INTO analytics.totals t USING billing.payments s ON t.id = s.id WHEN MATCHED THEN DELETE\"")]
    [InlineData("\"FROM billing.payments WHERE id = 1\"")]
    [InlineData("\"(SELECT * FROM billing.payments)\"")]
    [InlineData("$\"{Schema} FROM billing.payments\"")]
    [InlineData("\"SELECT * FROM billing.invoices i WHERE EXISTS (SELECT 1 FROM billing.payments p)\"")]
    [InlineData("\"WITH p AS (SELECT * FROM billing.payments) SELECT * FROM p\"")]
    [InlineData("\"SELECT EXTRACT(year FROM i.at), (SELECT max(id) FROM billing.payments) FROM billing.invoices i\"")]
    public void ReadingARelationTheOwnerDoesNotPublish_IsReported(string expression) {
        var run = RunLocal(Analytics(expression));

        var diagnostic = run.Diagnostics.Should().ContainSingle().Subject;
        diagnostic.Id.Should().Be("ELMOD020");
        diagnostic.Severity.Should().Be(DiagnosticSeverity.Error);
        diagnostic.GetMessage(CultureInfo.InvariantCulture).Should()
            .Contain("Module 'Analytics' reads 'billing.payments', which module 'Billing' keeps private");
        diagnostic.Location.SourceSpan.Length.Should().BeGreaterThan(0, "it points at the SQL text");
    }

    [Theory]
    [InlineData("\"SELECT * FROM billing.invoices\"")]
    [InlineData("\"-- FROM billing.payments\\nSELECT 1\"")]
    [InlineData("\"/* JOIN billing.payments /* nested */ */ SELECT 1\"")]
    [InlineData("\"SELECT 'FROM billing.payments'\"")]
    [InlineData("\"SELECT * FROM \\\"Billing\\\".payments\"")]
    [InlineData("\"SELECT * FROM payments\"")]
    [InlineData("\"SELECT * FROM analytics.totals\"")]
    [InlineData("\"SELECT * FROM pg_catalog.pg_class\"")]
    [InlineData("\"SELECT 1 WHERE a IS DISTINCT FROM billing.payments\"")]
    [InlineData("\"SELECT * FROM billing.invoices FOR UPDATE\"")]
    // A FROM inside a function's parentheses takes a field, not a relation.
    [InlineData("\"SELECT EXTRACT(year FROM billing.payments), TRIM(BOTH FROM billing.payments) FROM billing.invoices\"")]
    // Prose is not SQL text, whatever it says after "from".
    [InlineData("\"Loaded the totals from billing.payments\"")]
    [InlineData("$\"Imported {1} rows from billing.payments\"")]
    // A schema no module this build knows owns is the host's to judge (ELMOD027).
    [InlineData("\"SELECT * FROM reporting.totals\"")]
    public void ReadingThePublishedSurface_OrNoRelationOfAnotherModule_IsAllowed(string expression) {
        var run = RunLocal(Analytics(expression));

        run.Diagnostics.Should().BeEmpty();
    }

    [Fact]
    public void ARecordOfAnotherModulesRelation_IsARead() {
        var run = RunLocal(Usings + Billing +
                           """
                           namespace Acme.Analytics {
                               [AppModule("Analytics", Schema = "analytics")]
                               public static partial class AnalyticsModule { }

                               [Elarion.Sql.SqlRecord("billing.payments")]
                               public sealed partial record PaymentRow(long Id);

                               [Elarion.Sql.SqlRecord("billing.invoices")]
                               public sealed partial record InvoiceRow(long Id);
                           }
                           """);

        run.Diagnostics.Should().ContainSingle(d => d.Id == "ELMOD020")
            .Which.GetMessage(CultureInfo.InvariantCulture).Should().Contain("'billing.payments'");
    }

    // --- ELMOD021: a write of another module's relation -------------------------------------------------------------

    [Theory]
    [InlineData("INSERT INTO billing.invoices (id) VALUES (1)")]
    [InlineData("UPDATE billing.invoices SET paid = true")]
    [InlineData("DELETE FROM billing.invoices WHERE id = 1")]
    [InlineData("MERGE INTO billing.invoices t USING analytics.totals s ON t.id = s.id WHEN MATCHED THEN DELETE")]
    [InlineData("TRUNCATE billing.invoices")]
    [InlineData("UPDATE billing.payments SET paid = true")]
    public void WritingARelationOfAnotherModule_IsReported_PublishedOrNot(string sql) {
        var run = RunLocal(Analytics("\"" + sql + "\""));

        var diagnostic = run.Diagnostics.Should().ContainSingle().Subject;
        diagnostic.Id.Should().Be("ELMOD021");
        diagnostic.GetMessage(CultureInfo.InvariantCulture).Should().Contain("Module 'Analytics' writes 'billing.");
    }

    [Theory]
    [InlineData("INSERT INTO analytics.totals SELECT * FROM billing.invoices")]
    [InlineData("INSERT INTO analytics.totals (id) VALUES (1) ON CONFLICT (id) DO UPDATE SET id = 1")]
    public void WritingItsOwnSchema_IsAllowed(string sql) {
        RunLocal(Analytics("\"" + sql + "\"")).Diagnostics.Should().BeEmpty();
    }

    // --- ELMOD022: a migration script naming an optional source -----------------------------------------------------

    private static string AnalyticsWithOptionalPayroll =>
        Usings + Billing + Payroll +
        """
        namespace Acme.Analytics {
            [AppModule("Analytics", Schema = "analytics")]
            public static partial class AnalyticsModule { }

            internal sealed class InvoiceTotals {
                public const string Sql = "SELECT * FROM billing.invoices";
            }

            public sealed record EarningsQuery : IQuery;

            [Operation("analytics.earnings")]
            [OptionalSource("Payroll")]
            public sealed class Earnings : IHandler<EarningsQuery, Result<int>> {
                private const string Sql = "SELECT sum(amount) FROM payroll.earnings";

                public ValueTask<Result<int>> HandleAsync(EarningsQuery request, CancellationToken ct) =>
                    ValueTask.FromResult(Result<int>.Success(0));
            }
        }
        """;

    [Fact]
    public void AMigrationScriptNamingAnOptionalSource_IsReported_ARequiredSourceIsNot() {
        const string optional = "/proj/Analytics/Migrations/V1__earnings.sql";
        var run = RunLocal(
            AnalyticsWithOptionalPayroll,
            new InMemoryText(optional, "CREATE VIEW analytics.earnings AS\n  SELECT * FROM payroll.earnings;"),
            new InMemoryText("/proj/Analytics/Migrations/V2__invoices.sql",
                "CREATE VIEW analytics.invoices AS SELECT * FROM billing.invoices;"));

        var diagnostic = run.Diagnostics.Should().ContainSingle().Subject;
        diagnostic.Id.Should().Be("ELMOD022");
        diagnostic.GetMessage(CultureInfo.InvariantCulture).Should()
            .Contain("A migration script of module 'Analytics' names 'payroll.earnings' of module 'Payroll'");
        diagnostic.Location.GetLineSpan().Path.Should().Be(optional);
        diagnostic.Location.GetLineSpan().StartLinePosition.Line.Should().Be(1);
    }

    [Fact]
    public void AMigrationScriptOfAnotherModule_IsNotTheReadersScript() {
        // Placed under Billing's namespace, the script is Billing's, which reads Payroll as nothing optional.
        var run = RunLocal(
            AnalyticsWithOptionalPayroll,
            new InMemoryText("/proj/Billing/Migrations/V1__earnings.sql",
                "CREATE VIEW billing.earnings AS SELECT * FROM payroll.earnings;"));

        run.Diagnostics.Should().BeEmpty();
    }

    // --- ELMOD029: SECURITY DEFINER in a module's migration script ---------------------------------------------------

    [Fact]
    public void SecurityDefinerInAModulesMigrationScript_IsWarned() {
        const string script = "/proj/Analytics/Migrations/V1__totals.sql";
        var run = RunLocal(
            AnalyticsWithOptionalPayroll,
            new InMemoryText(script,
                """
                -- Not SECURITY DEFINER: the totals run as the caller.
                CREATE FUNCTION analytics.totals() RETURNS bigint LANGUAGE sql
                    Security   Definer
                    AS $$ SELECT count(*) FROM analytics.rows $$;
                COMMENT ON FUNCTION analytics.totals() IS 'was SECURITY DEFINER once';
                /* SECURITY DEFINER */
                """),
            // A script of no module, and a .sql file that is no migration script, are not warned.
            new InMemoryText("/proj/Tools/V1__tool.sql",
                "CREATE FUNCTION tool() RETURNS int SECURITY DEFINER AS $$ SELECT 1 $$ LANGUAGE sql;"),
            new InMemoryText("/proj/Analytics/Queries/totals.sql",
                "CREATE FUNCTION analytics.t() RETURNS int SECURITY DEFINER AS $$ SELECT 1 $$ LANGUAGE sql;"));

        var diagnostic = run.Diagnostics.Should().ContainSingle().Subject;
        diagnostic.Id.Should().Be("ELMOD029");
        diagnostic.Severity.Should().Be(DiagnosticSeverity.Warning);
        diagnostic.GetMessage(CultureInfo.InvariantCulture).Should()
            .StartWith("A migration script of module 'Analytics' declares SECURITY DEFINER");
        var span = diagnostic.Location.GetLineSpan();
        span.Path.Should().Be(script);
        span.StartLinePosition.Line.Should().Be(2);
        span.StartLinePosition.Character.Should().Be(4);
    }

    [Fact]
    public void SecurityInvoker_AndAStringOrARoleNamedDefiner_AreNotWarned() {
        var run = RunLocal(
            AnalyticsWithOptionalPayroll,
            new InMemoryText("/proj/Analytics/Migrations/V1__totals.sql",
                """
                CREATE FUNCTION analytics.totals() RETURNS bigint LANGUAGE sql SECURITY INVOKER AS $$ SELECT 1 $$;
                GRANT USAGE ON SCHEMA analytics TO definer;
                SELECT 'SECURITY DEFINER';
                """));

        run.Diagnostics.Should().BeEmpty();
    }

    // --- ELMOD023: an invalid read surface --------------------------------------------------------------------------

    [Theory]
    [InlineData("[AppModule(\"Billing\", Schema = \"billing\")] [ReadSurface(\"invoices\")]", "which is not a schema-qualified name")]
    [InlineData("[AppModule(\"Billing\", Schema = \"billing\")] [ReadSurface(\"payroll.invoices\")]", "which is not in the module's schema 'billing'")]
    [InlineData("[AppModule(\"Billing\")] [ReadSurface(\"billing.invoices\")]", "but the module declares no Schema")]
    [InlineData("[AppModule(\"Billing\", Schema = \"billing\")] [ReadSurface(\"billing.invoices\", \"billing.invoices\")]", "names 'billing.invoices' twice")]
    [InlineData("[ReadSurface(\"billing.invoices\")]", "belongs to no module")]
    public void AnInvalidReadSurface_IsReported(string attributes, string reason) {
        var run = RunLocal(Usings + "namespace Acme.Billing {\n    " + attributes +
                           "\n    public static partial class BillingModule { }\n}\n");

        var diagnostic = run.Diagnostics.Should().ContainSingle().Subject;
        diagnostic.Id.Should().Be("ELMOD023");
        diagnostic.GetMessage(CultureInfo.InvariantCulture).Should().Contain(reason);
    }

    [Fact]
    public void AContractAssemblysSurface_IsCheckedAgainstItsModulesSchema_ByTheModulesBuild() {
        var contract = Image(
            """
            [assembly: Elarion.Abstractions.Modules.ModuleContracts("Billing")]
            [assembly: Elarion.Abstractions.Modules.ReadSurface("payroll.invoices")]
            namespace Acme.Billing.Contract { public interface IBillingMarker { } }
            """, "Acme.Billing.Contract");

        var run = RunLocal(Usings +
                           """
                           namespace Acme.Billing {
                               [AppModule("Billing", Schema = "billing")]
                               public static partial class BillingModule { }
                           }
                           """, [contract]);

        run.Diagnostics.Should().ContainSingle(d => d.Id == "ELMOD023")
            .Which.GetMessage(CultureInfo.InvariantCulture).Should().Contain("not in the module's schema 'billing'");
    }

    // --- ELMOD026: an invalid [OptionalSource] ----------------------------------------------------------------------

    [Theory]
    [InlineData(
        "[OptionalSource(\"Payroll\")] public sealed class NotAHandler { }",
        "is not on a handler")]
    [InlineData(
        "[OptionalSource(\"Payroll\")] public sealed class Plain : IHandler<Q, string> { public ValueTask<string> HandleAsync(Q request, CancellationToken ct) => new(\"x\"); }",
        "cannot carry a failure")]
    [InlineData(
        "[OptionalSource(\"Analytics\")] public sealed class Own : IHandler<Q, Result<int>> { public ValueTask<Result<int>> HandleAsync(Q request, CancellationToken ct) => new(Result<int>.Success(1)); }",
        "names its own module 'Analytics'")]
    public void AnInvalidOptionalSource_IsReported(string declaration, string reason) {
        var run = RunLocal(Usings +
                           "namespace Acme.Analytics {\n" +
                           "    [AppModule(\"Analytics\", Schema = \"analytics\")] public static partial class AnalyticsModule { }\n" +
                           "    public sealed record Q : IQuery;\n" +
                           "    " + declaration + "\n}\n");

        var diagnostic = run.Diagnostics.Should().ContainSingle().Subject;
        diagnostic.Id.Should().Be("ELMOD026");
        diagnostic.GetMessage(CultureInfo.InvariantCulture).Should().Contain(reason);
    }

    [Fact]
    public void TheManifest_RecordsTheSurface_TheReads_AndTheOptionalSources() {
        var run = RunLocal(AnalyticsWithOptionalPayroll);

        run.Diagnostics.Should().BeEmpty();
        run.Manifest.Should().Contain("\"Elarion.Manifest.ReadSurface.v1\", \"7:Billing16:billing.invoices\"")
            .And.Contain("\"Elarion.Manifest.ReadSurface.v1\", \"7:Payroll16:payroll.earnings\"")
            .And.Contain("\"Elarion.Manifest.OptionalSource.v1\", \"9:Analytics7:Payroll\"")
            .And.Contain("\"Elarion.Manifest.Reads.v1\", \"9:Analytics16:billing.invoices1:R1:C7:Billing0:\"")
            .And.Contain("\"Elarion.Manifest.Reads.v1\", \"9:Analytics16:payroll.earnings1:R1:C7:Payroll9:7:Payroll\"");
    }

    // --- The composition: derived read dependencies, ELMOD024, ELMOD025 ---------------------------------------------

    private const string BillingContract =
        """
        [assembly: Elarion.Abstractions.Modules.ModuleContracts("Billing")]
        [assembly: Elarion.Abstractions.Modules.ReadSurface("billing.invoices")]
        namespace Acme.Billing.Contract { public interface IBillingMarker { } }
        """;

    private const string BillingImplementation =
        """
        namespace Acme.Billing {
            [Elarion.Abstractions.Modules.AppModule("Billing", Schema = "billing")]
            [Elarion.Abstractions.Modules.ReadSurface("billing.customers")]
            public static partial class BillingModule { }
        }
        """;

    private const string PayrollContract =
        """
        [assembly: Elarion.Abstractions.Modules.ModuleContracts("Payroll")]
        [assembly: Elarion.Abstractions.Modules.ReadSurface("payroll.earnings")]
        namespace Acme.Payroll.Contract { public interface IPayrollMarker { } }
        """;

    private const string PayrollImplementation =
        """
        namespace Acme.Payroll {
            [Elarion.Abstractions.Modules.AppModule("Payroll", Schema = "payroll")]
            public static partial class PayrollModule { }
        }
        """;

    // A module named to sort before what it reads, so the order the bootstrapper emits shows the read dependency. It
    // reads Billing's contract surface (invoices) and its implementation's (customers), which its own build cannot see.
    private static string AnalyticsModule(string billingSql = "SELECT * FROM billing.invoices i JOIN billing.customers c ON c.id = i.customer_id") {
        return Usings +
               """
               namespace Acme.Analytics {
                   [AppModule("Analytics", Schema = "analytics")]
                   public static partial class AnalyticsModule { }

                   internal sealed class InvoiceTotals {
               """ +
               "\n        public const string Sql = \"" + billingSql + "\";\n" +
               """
                   }

                   public sealed record EarningsQuery : IQuery;

                   [Operation("analytics.earnings")]
                   [OptionalSource("Payroll")]
                   public sealed class Earnings : IHandler<EarningsQuery, Result<int>> {
                       private const string Sql = "SELECT sum(amount) FROM payroll.earnings";

                       public ValueTask<Result<int>> HandleAsync(EarningsQuery request, CancellationToken ct) =>
                           ValueTask.FromResult(Result<int>.Success(0));
                   }
               }
               """;
    }

    [Fact]
    public void ReadDependencies_OrderTheModulesAndTheirStreams_AndDescribeTheComposition_ButNotTheSwitches() {
        var billingContract = Image(BillingContract, "Acme.Billing.Contract");
        var billing = Image(BillingImplementation, "Acme.Billing", billingContract);
        var payrollContract = Image(PayrollContract, "Acme.Payroll.Contract");
        var payroll = Image(PayrollImplementation, "Acme.Payroll", payrollContract);
        var analytics = Image(AnalyticsModule(), "Acme.Analytics", billingContract, payrollContract);

        var run = RunBootstrapper(billingContract, billing, payrollContract, payroll, analytics);

        run.Diagnostics.Should().NotContain(d => d.Severity >= DiagnosticSeverity.Warning);
        run.Source.Should().Contain("return new string[] { \"Billing\", \"Payroll\", \"Analytics\" };");
        var streams = Streams(run.Source);
        streams["Analytics"].Should().Contain("DependsOn = new string[] { \"Billing\", \"Payroll\" },");
        streams["Billing"].Should().Contain(
            "ReadSurface = new string[] { \"billing.customers\", \"billing.invoices\" },");
        streams["Payroll"].Should().Contain("ReadSurface = new string[] { \"payroll.earnings\" },");
        streams["Analytics"].Should().NotContain("ReadSurface");

        var analyticsDescription = Description(run.Source, "Analytics");
        analyticsDescription.Should().Contain("Reads = new string[] { \"Billing\" },")
            .And.Contain("OptionalReads = new string[] { \"Payroll\" },")
            .And.NotContain("DependsOn");
        Description(run.Source, "Billing").Should()
            .Contain("ReadSurface = new string[] { \"billing.customers\", \"billing.invoices\" },");

        // Switching a source off keeps its tables, so a reader of it starts regardless.
        run.Source.Should().Contain("new global::Elarion.Modules.ModuleSwitch { Name = \"Analytics\" },");
        run.AssertCompiles();
    }

    [Fact]
    public void AnOptionalSourceTheApplicationDoesNotCompose_IsNoError_AndOrdersNothing() {
        var billingContract = Image(BillingContract, "Acme.Billing.Contract");
        var billing = Image(BillingImplementation, "Acme.Billing", billingContract);
        var payrollContract = Image(PayrollContract, "Acme.Payroll.Contract");
        var analytics = Image(AnalyticsModule(), "Acme.Analytics", billingContract, payrollContract);

        var run = RunBootstrapper(billingContract, billing, analytics);

        run.Diagnostics.Should().NotContain(d => d.Severity >= DiagnosticSeverity.Warning);
        Streams(run.Source)["Analytics"].Should().Contain("DependsOn = new string[] { \"Billing\" },");
        Description(run.Source, "Analytics").Should().Contain("OptionalReads = new string[] { \"Payroll\" },");
        run.AssertCompiles();
    }

    [Fact]
    public void ARequiredSourceTheApplicationDoesNotCompose_IsReportedByTheHost() {
        var billingContract = Image(BillingContract, "Acme.Billing.Contract");
        var payrollContract = Image(PayrollContract, "Acme.Payroll.Contract");
        var analytics = Image(AnalyticsModule("SELECT * FROM billing.invoices"), "Acme.Analytics", billingContract,
            payrollContract);

        var run = RunBootstrapper(billingContract, analytics);

        var diagnostic = run.Diagnostics.Should().ContainSingle(d => d.Id == "ELMOD024").Subject;
        diagnostic.Severity.Should().Be(DiagnosticSeverity.Error);
        diagnostic.GetMessage(CultureInfo.InvariantCulture).Should()
            .Contain("Module 'Analytics' reads 'billing.invoices' of module 'Billing', which the application does not compose");
    }

    [Fact]
    public void ARequiredSourceTheHostsOwnModuleReads_IsReportedByTheHost_WhenNotComposed() {
        var billingContract = Image(BillingContract, "Acme.Billing.Contract");

        var run = RunBootstrapper(
            Usings +
            """
            namespace Host.Reports {
                [AppModule("Reports", Schema = "reports")]
                public static partial class ReportsModule { }

                internal sealed class Totals { public const string Sql = "SELECT * FROM billing.invoices"; }
            }
            """,
            billingContract);

        run.Diagnostics.Should().ContainSingle(d => d.Id == "ELMOD024")
            .Which.Location.SourceSpan.Length.Should().BeGreaterThan(0);
    }

    [Fact]
    public void AReadTheReadersBuildCouldNotCheck_IsCheckedByTheHost() {
        var billingContract = Image(BillingContract, "Acme.Billing.Contract");
        var billing = Image(BillingImplementation, "Acme.Billing", billingContract);
        var payrollContract = Image(PayrollContract, "Acme.Payroll.Contract");
        // The reader sees only Billing's contract, which does not say whether billing.ledger is published.
        var analytics = Image(AnalyticsModule("SELECT * FROM billing.ledger"), "Acme.Analytics", billingContract,
            payrollContract);

        var run = RunBootstrapper(billingContract, billing, analytics);

        var diagnostic = run.Diagnostics.Should().ContainSingle(d => d.Id == "ELMOD025").Subject;
        diagnostic.Severity.Should().Be(DiagnosticSeverity.Error);
        diagnostic.GetMessage(CultureInfo.InvariantCulture).Should()
            .Contain("Module 'Analytics' reads 'billing.ledger', which module 'Billing' keeps private");
        run.Diagnostics.Should().NotContain(d => d.Id == "ELMOD020");
    }

    // --- ELMOD027: a relation in a schema no module of the application owns -----------------------------------------

    // A packaged module that references nothing of Payroll: its build cannot know whose schema payroll is. The handler's
    // attributes are C# source placed before it.
    private static string ReportsModule(string sql, string handlerAttributes = "", string assemblyAttributes = "") {
        return Usings + assemblyAttributes +
               """

               namespace Acme.Reports {
                   [AppModule("Reports", Schema = "reports")]
                   public static partial class ReportsModule { }

                   public sealed record EarningsQuery : IQuery;

                   [Operation("reports.earnings")]
               """ +
               "\n    " + handlerAttributes + "\n" +
               "    public sealed class Earnings : IHandler<EarningsQuery, Result<int>> {\n" +
               "        private const string Sql = \"" + sql + "\";\n" +
               """

                       public ValueTask<Result<int>> HandleAsync(EarningsQuery request, CancellationToken ct) =>
                           ValueTask.FromResult(Result<int>.Success(0));
                   }
               }
               """;
    }

    [Fact]
    public void ARelationInASchemaNoComposedModuleOwns_IsReportedByTheHost() {
        var reports = Image(ReportsModule("SELECT sum(amount) FROM payroll.earnings"), "Acme.Reports");

        var run = RunBootstrapper(reports);

        var diagnostic = run.Diagnostics.Should().ContainSingle(d => d.Id == "ELMOD027").Subject;
        diagnostic.Severity.Should().Be(DiagnosticSeverity.Error);
        diagnostic.GetMessage(CultureInfo.InvariantCulture).Should()
            .Contain("Module 'Reports' names 'payroll.earnings', in schema 'payroll', which no module of the application owns");
    }

    [Fact]
    public void ARelationInASchemaNoComposedModuleOwns_InAMigrationScript_IsReportedByTheHost() {
        // The module's code names nothing of payroll; its migration script builds a view on it.
        var reports = Image(ReportsModule("SELECT 1"), "Acme.Reports", [], [
            new InMemoryText("/proj/Reports/Migrations/V1__earnings.sql",
                "CREATE VIEW reports.earnings AS SELECT sum(amount) FROM payroll.earnings;")
        ]);

        var run = RunBootstrapper(reports);

        run.Diagnostics.Should().ContainSingle(d => d.Id == "ELMOD027")
            .Which.GetMessage(CultureInfo.InvariantCulture).Should()
            .Contain("Module 'Reports' names 'payroll.earnings', in schema 'payroll', which no module of the application owns");
    }

    [Fact]
    public void ARelationInASchemaNoModuleOwns_IsReportedForTheHostsOwnModule() {
        var run = RunBootstrapper(ReportsModule("SELECT sum(amount) FROM payroll.earnings"));

        run.Diagnostics.Should().ContainSingle(d => d.Id == "ELMOD027")
            .Which.Location.SourceSpan.Length.Should().BeGreaterThan(0, "it points at the SQL text");
    }

    [Fact]
    public void AnUnknownSchemaReadUnderAnOptionalSourceTheApplicationDoesNotCompose_IsThatSourcesRead() {
        var reports = Image(ReportsModule("SELECT sum(amount) FROM payroll.earnings", "[OptionalSource(\"Payroll\")]"),
            "Acme.Reports");

        var run = RunBootstrapper(reports);

        run.Diagnostics.Should().NotContain(d => d.Severity >= DiagnosticSeverity.Warning);
        Description(run.Source, "Reports").Should().Contain("OptionalReads = new string[] { \"Payroll\" },");
    }

    [Fact]
    public void AnUnknownSchemaReadUnderAnOptionalSourceTheApplicationComposes_IsStillReported() {
        // Billing is composed and its schema is billing, so payroll cannot be the schema of Reports's optional source.
        var billingContract = Image(BillingContract, "Acme.Billing.Contract");
        var billing = Image(BillingImplementation, "Acme.Billing", billingContract);
        var reports = Image(ReportsModule("SELECT sum(amount) FROM payroll.earnings", "[OptionalSource(\"Billing\")]"),
            "Acme.Reports");

        var run = RunBootstrapper(billingContract, billing, reports);

        run.Diagnostics.Should().ContainSingle(d => d.Id == "ELMOD027");
    }

    [Theory]
    [InlineData("SELECT * FROM public.settings", "", "")]
    [InlineData("SELECT * FROM pg_catalog.pg_class", "", "")]
    [InlineData("SELECT * FROM information_schema.tables", "", "")]
    [InlineData("SELECT * FROM cron.job", "[assembly: ExternalSchema(\"cron\")]", "")]
    [InlineData("SELECT * FROM cron.job", "", "[assembly: Elarion.Abstractions.Modules.ExternalSchema(\"partman\", \"cron\")]")]
    public void ASharedOrDeclaredExternalSchema_IsNotReported(string sql, string moduleAttribute, string hostAttribute) {
        var reports = Image(ReportsModule(sql, assemblyAttributes: moduleAttribute), "Acme.Reports");

        var run = RunBootstrapper(hostAttribute + "\nnamespace Host { internal static class Marker { } }", reports);

        run.Diagnostics.Should().NotContain(d => d.Severity >= DiagnosticSeverity.Warning);
    }

    // --- The optional-source gate in the handler pipeline -----------------------------------------------------------

    [Fact]
    public void AHandlerWithAnOptionalSource_GetsTheGate_WhereTheFeatureGateSits() {
        var source = Usings +
                     """
                     namespace Acme.Analytics {
                         [AppModule("Analytics")]
                         public static partial class AnalyticsModule { }

                         public sealed record EarningsQuery : IQuery;

                         [Operation("analytics.earnings")]
                         [OptionalSource("Payroll")]
                         [Elarion.Abstractions.Features.FeatureGate("earnings")]
                         public sealed class Earnings : IHandler<EarningsQuery, Result<int>> {
                             public ValueTask<Result<int>> HandleAsync(EarningsQuery request, CancellationToken ct) =>
                                 ValueTask.FromResult(Result<int>.Success(0));
                         }

                         public sealed record PlainQuery : IQuery;

                         [Operation("analytics.plain")]
                         public sealed class Plain : IHandler<PlainQuery, Result<int>> {
                             public ValueTask<Result<int>> HandleAsync(PlainQuery request, CancellationToken ct) =>
                                 ValueTask.FromResult(Result<int>.Success(0));
                         }
                     }
                     """;

        var compilation = Compile(source, "Acme.Analytics", [], [new HandlerRegistrationGenerator(), new ModuleDefaultServicesGenerator()], out var trees);
        var earnings = trees["Acme_Analytics_Earnings.g.cs"];

        earnings.Should().Contain("new global::Elarion.Pipeline.OptionalSourceGateDecorator<global::Acme.Analytics.EarningsQuery, global::Elarion.Abstractions.Result<int>>(")
            .And.Contain("sp.GetService<global::Elarion.Hosting.ElarionCompositionDescription>()");
        // Inside authorization, beside the feature gate: decorators are applied innermost first.
        earnings.IndexOf("OptionalSourceGateDecorator", StringComparison.Ordinal).Should()
            .BeGreaterThan(earnings.IndexOf("FeatureGateDecorator<", StringComparison.Ordinal))
            .And.BeLessThan(earnings.IndexOf("AuthorizationDecorator<", StringComparison.Ordinal));
        trees["Acme_Analytics_Plain.g.cs"].Should().NotContain("OptionalSourceGateDecorator");
        compilation.GetDiagnostics(TestContext.Current.CancellationToken)
            .Where(d => d.Severity == DiagnosticSeverity.Error).Should().BeEmpty();
    }

    // --- Incrementality ---------------------------------------------------------------------------------------------

    [Fact]
    public void ReusesOutputsAfterIrrelevantEdit() {
        GeneratorCacheAssert.ReusesOutputsAfterIrrelevantEdit(
            new ModuleReadManifestGenerator(),
            AnalyticsWithOptionalPayroll,
            "ModuleReadsCode",
            "ModuleReadsRecords",
            "ModuleReadsScripts",
            "ModuleReadsSnapshot",
            "ModuleReadsReferences",
            "ModuleReadsContracts",
            "ModuleReads");
    }

    [Fact]
    public void TheReadsStayCached_WhenAnUnrelatedFileChanges() {
        GeneratorCacheAssert.ReusesDiscoveryAfterUnrelatedFileEdit(
            new ModuleReadManifestGenerator(), AnalyticsWithOptionalPayroll, "ModuleReadsRecords", "ModuleReads");
    }

    [Fact]
    public void TheBootstrapperReusesTheReads_AfterAnIrrelevantEdit() {
        GeneratorCacheAssert.ReusesOutputsAfterIrrelevantEdit(
            new AppModuleDiscoveryGenerator(), AnalyticsWithOptionalPayroll, "ModuleReadsExternalSchemas",
            "BootstrapperModuleReads", "Bootstrapper");
    }

    // --- Helpers ----------------------------------------------------------------------------------------------------

    private static readonly CSharpParseOptions ParseOptions = new(LanguageVersion.Preview);

    private sealed record LocalRun(IReadOnlyList<Diagnostic> Diagnostics, string? Manifest);

    private static LocalRun RunLocal(string source, params AdditionalText[] scripts) {
        return RunLocal(source, [], scripts);
    }

    private static LocalRun RunLocal(string source, MetadataReference[] references, params AdditionalText[] scripts) {
        var compilation = CSharpCompilation.Create(
            "Acme.Local",
            [CSharpSyntaxTree.ParseText(source, ParseOptions)],
            CreateMetadataReferences().Concat(references),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        compilation.GetDiagnostics(TestContext.Current.CancellationToken)
            .Where(d => d.Severity == DiagnosticSeverity.Error).Should().BeEmpty("the test source must compile");

        var options = new RootNamespaceOptions("Acme",
            properties: new Dictionary<string, string> { ["ProjectDir"] = "/proj/" });
        GeneratorDriver driver = CSharpGeneratorDriver.Create(
            [new ModuleReadManifestGenerator().AsSourceGenerator()],
            additionalTexts: scripts,
            parseOptions: ParseOptions,
            optionsProvider: options);
        var result = driver.RunGenerators(compilation, TestContext.Current.CancellationToken).GetRunResult();
        var manifest = result.GeneratedTrees
            .SingleOrDefault(tree => tree.FilePath.EndsWith("ElarionModuleReads.g.cs", StringComparison.Ordinal))
            ?.GetText(TestContext.Current.CancellationToken).ToString();

        // The code half of ELMOD035 is the analyzer's, so that a pragma suppresses it; a suppressed one is kept, marked.
        var analyzed = compilation.WithAnalyzers(
                [new IncompleteRelationNameAnalyzer()],
                new CompilationWithAnalyzersOptions(
                    new AnalyzerOptions([.. scripts], options), null, true, false, reportSuppressedDiagnostics: true))
            .GetAnalyzerDiagnosticsAsync(TestContext.Current.CancellationToken).GetAwaiter().GetResult();
        return new LocalRun([.. result.Diagnostics, .. analyzed], manifest);
    }

    // The generators an Elarion assembly's own build runs.
    private static IIncrementalGenerator[] AssemblyGenerators() {
        return [
            new ElarionManifestGenerator(),
            new ModuleDefaultServicesGenerator(),
            new ModuleServiceRegistrationGenerator(),
            new HandlerRegistrationGenerator(),
            new ModuleReadManifestGenerator()
        ];
    }

    private static Compilation Compile(string source, string assemblyName, MetadataReference[] references,
        IIncrementalGenerator[] generators, out Dictionary<string, string> generated, AdditionalText[]? scripts = null) {
        Compilation compilation = CSharpCompilation.Create(
            assemblyName,
            [CSharpSyntaxTree.ParseText(source, ParseOptions)],
            CreateMetadataReferences().Concat(references),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        // Scripts are placed as their embedded resource names place them: the root namespace, then the folders under
        // the project directory.
        GeneratorDriver driver = scripts is null
            ? CSharpGeneratorDriver.Create(
                generators.Select(static generator => generator.AsSourceGenerator()),
                parseOptions: ParseOptions)
            : CSharpGeneratorDriver.Create(
                generators.Select(static generator => generator.AsSourceGenerator()),
                additionalTexts: scripts,
                parseOptions: ParseOptions,
                optionsProvider: new RootNamespaceOptions("Acme",
                    properties: new Dictionary<string, string> { ["ProjectDir"] = "/proj/" }));
        driver = driver.RunGeneratorsAndUpdateCompilation(
            compilation, out compilation, out var diagnostics, TestContext.Current.CancellationToken);
        diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).Should().BeEmpty();
        generated = driver.GetRunResult().GeneratedTrees.ToDictionary(
            tree => Path.GetFileName(tree.FilePath),
            tree => tree.GetText(TestContext.Current.CancellationToken).ToString(),
            StringComparer.Ordinal);
        return compilation;
    }

    private static MetadataReference Image(string source, string assemblyName, params MetadataReference[] references) {
        return Image(source, assemblyName, references, null);
    }

    private static MetadataReference Image(string source, string assemblyName, MetadataReference[] references,
        AdditionalText[]? scripts) {
        var compilation = Compile(source, assemblyName, references, AssemblyGenerators(), out _, scripts);
        compilation.GetDiagnostics(TestContext.Current.CancellationToken)
            .Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)
            .Should().BeEmpty();

        using var stream = new MemoryStream();
        compilation.Emit(stream, cancellationToken: TestContext.Current.CancellationToken).Success.Should().BeTrue();
        return MetadataReference.CreateFromImage(stream.ToArray());
    }

    private sealed record BootstrapperRun(string Source, ImmutableArray<Diagnostic> Diagnostics, Compilation Output) {
        public void AssertCompiles() {
            Output.GetDiagnostics(TestContext.Current.CancellationToken)
                .Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)
                .Should().BeEmpty();
        }
    }

    private static BootstrapperRun RunBootstrapper(params MetadataReference[] references) {
        return RunBootstrapper("namespace Host { internal static class Marker { } }", references);
    }

    private static BootstrapperRun RunBootstrapper(string hostSource, params MetadataReference[] references) {
        var hostCompilation = CSharpCompilation.Create(
            "Host",
            [CSharpSyntaxTree.ParseText(hostSource, ParseOptions)],
            CreateMetadataReferences().Concat(references),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        GeneratorDriver driver = CSharpGeneratorDriver.Create(
            [
                new AppModuleDiscoveryGenerator().AsSourceGenerator(),
                new ModuleServiceRegistrationGenerator().AsSourceGenerator(),
                new ModuleDefaultServicesGenerator().AsSourceGenerator()
            ],
            parseOptions: ParseOptions,
            optionsProvider: RootNamespaceOptions.Host);
        driver = driver.RunGeneratorsAndUpdateCompilation(
            hostCompilation, out var output, out _, TestContext.Current.CancellationToken);

        var result = driver.GetRunResult();
        var source = result.GeneratedTrees
            .Single(tree => tree.FilePath.EndsWith("ElarionBootstrapper.g.cs", StringComparison.Ordinal))
            .GetText(TestContext.Current.CancellationToken)
            .ToString();
        return new BootstrapperRun(source, result.Diagnostics, output);
    }

    // Each migration stream the bootstrapper registers, by module name.
    private static Dictionary<string, string> Streams(string source) {
        const string marker = "AddElarionMigrationStream(services, ";
        var streams = new Dictionary<string, string>(StringComparer.Ordinal);
        var index = source.IndexOf(marker, StringComparison.Ordinal);
        while (index >= 0) {
            var end = source.IndexOf("});", index, StringComparison.Ordinal);
            var stream = source.Substring(index, end - index);
            var nameStart = stream.IndexOf("Name = \"", StringComparison.Ordinal) + "Name = \"".Length;
            streams[stream.Substring(nameStart, stream.IndexOf('"', nameStart) - nameStart)] = stream;
            index = source.IndexOf(marker, end, StringComparison.Ordinal);
        }

        return streams;
    }

    // A module's entry in the composition description.
    private static string Description(string source, string module) {
        var start = source.IndexOf("new global::Elarion.Hosting.ElarionComposedModule\n", StringComparison.Ordinal);
        start.Should().BeGreaterThanOrEqualTo(0);
        var name = source.IndexOf($"Name = \"{module}\",", start, StringComparison.Ordinal);
        name.Should().BeGreaterThanOrEqualTo(0);
        return source.Substring(name, source.IndexOf("\n                },", name, StringComparison.Ordinal) - name);
    }

    private static IReadOnlyList<MetadataReference> CreateMetadataReferences() {
        var trustedPlatformAssemblies = (string?)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES");
        trustedPlatformAssemblies.Should().NotBeNull();

        // The hosts these tests compose see only the modules they declare (ADR-0207).
        return SharedMetadataReferences.WithoutPackagedModules(trustedPlatformAssemblies!.Split(Path.PathSeparator))
            .Select(path => SharedMetadataReferences.FromFile(path))
            .ToArray();
    }

    private sealed class InMemoryText(string path, string text) : AdditionalText {
        public override string Path { get; } = path;

        public override SourceText GetText(CancellationToken cancellationToken = default) {
            return SourceText.From(text);
        }
    }
}
