using System.Globalization;
using System.Xml.Linq;
using AwesomeAssertions;
using Microsoft.CodeAnalysis;
using Xunit;

namespace Elarion.Tests.Generators;

/// <summary>
/// <c>ELMOD035</c> (spec 0089, FR-017 to FR-019): a relation name a module's SQL text completes at run time, which the
/// build cannot read and so cannot check against the module boundary, is warned at the text, once per text; a computed
/// value where a value stands is no name, and code of no module crosses no boundary.
/// </summary>
public sealed partial class ModuleReadSurfaceGeneratorTests {
    private static Diagnostic Incomplete(LocalRun run) {
        return run.Diagnostics.Should().ContainSingle(d => d.Id == "ELMOD035").Subject;
    }

    [Theory]
    // Beside an interpolated value.
    [InlineData("$\"SELECT * FROM billing.{Schema}\"", "billing.{…}")]
    [InlineData("$\"SELECT * FROM billing.payments_{Schema}\"", "billing.payments_{…}")]
    [InlineData("$\"SELECT * FROM {Schema}.payments\"", "{…}.payments")]
    [InlineData("$\"SELECT * FROM {Schema}\"", "{…}")]
    [InlineData("$\"DELETE FROM payments{Schema} WHERE id = 1\"", "payments{…}")]
    // Beside a concatenated value.
    [InlineData("\"SELECT * FROM billing.\" + Schema", "billing.{…}")]
    [InlineData("\"SELECT * FROM \" + Schema + \" WHERE id = 1\"", "{…}")]
    [InlineData("\"INSERT INTO billing.payments_\" + Schema + \" (id) VALUES (1)\"", "billing.payments_{…}")]
    // Beside a format placeholder.
    [InlineData("string.Format(\"SELECT * FROM billing.{0}\", Schema)", "billing.{0}")]
    [InlineData("string.Format(\"UPDATE {0}.payments SET paid = true\", Schema)", "{0}.payments")]
    // Before a dot that leads nowhere.
    [InlineData("\"SELECT * FROM billing.\"", "billing.")]
    public void ARelationNameCompletedAtRunTime_IsWarned(string expression, string fragment) {
        var run = RunLocal(Analytics(expression), BillingSnapshot);

        var diagnostic = Incomplete(run);
        diagnostic.Severity.Should().Be(DiagnosticSeverity.Warning);
        diagnostic.GetMessage(CultureInfo.InvariantCulture).Should()
            .Contain($"Module 'Analytics' completes the relation name '{fragment}' at run time");
        diagnostic.Location.GetLineSpan().StartLinePosition.Line.Should().Be(Line(Analytics(expression), "Sql ="),
            "it is reported at the text");
        run.Diagnostics.Where(d => d.Id != "ELMOD035").Should().BeEmpty(
            "the part the text holds is no read of a relation (spec 0039, FR-043)");
    }

    [Theory]
    [InlineData("CREATE VIEW analytics.paid AS\n  SELECT * FROM {schema}.payments;", "{schema}.payments", 1)]
    [InlineData("CREATE VIEW analytics.paid AS\n  SELECT * FROM billing.%I;", "billing.%I", 1)]
    [InlineData("INSERT INTO analytics.totals SELECT * FROM billing.{0};", "billing.{0}", 0)]
    [InlineData("CREATE VIEW analytics.paid AS\n  SELECT * FROM billing.;", "billing.", 1)]
    public void ARelationNameCompletedAtRunTime_InAMigrationScript_IsWarned(string script, string fragment, int line) {
        var run = RunLocal(Analytics("\"SELECT 1\""), BillingSnapshot, new InMemoryText(AnalyticsScript, script));

        var diagnostic = Incomplete(run);
        diagnostic.GetMessage(CultureInfo.InvariantCulture).Should()
            .Contain($"Module 'Analytics' completes the relation name '{fragment}' at run time");
        var span = diagnostic.Location.GetLineSpan();
        span.Path.Should().Be(AnalyticsScript);
        span.StartLinePosition.Line.Should().Be(line, "it points at the name");
        diagnostic.Location.SourceSpan.Length.Should().Be(fragment.Length);
    }

    [Theory]
    [InlineData("$\"SELECT * FROM billing.invoices WHERE id = {Schema}\"")]
    [InlineData("$\"SELECT * FROM billing.invoices WHERE id = {Schema} AND total > {1}\"")]
    [InlineData("\"SELECT * FROM billing.invoices WHERE id = \" + Schema")]
    [InlineData("string.Format(\"SELECT * FROM billing.invoices WHERE id = {0}\", Schema)")]
    [InlineData("\"SELECT * FROM billing.invoices WHERE id = $1\"")]
    [InlineData("\"SELECT * FROM billing.invoices WHERE id = @id\"")]
    [InlineData("\"SELECT * FROM billing.invoices WHERE note = 'billing.'\"")]
    [InlineData("$\"SELECT * FROM billing.invoices LIMIT {1} OFFSET {2}\"")]
    [InlineData("$\"SELECT {Schema} FROM billing.invoices\"")]
    public void AComputedValue_IsNotWarned(string expression) {
        RunLocal(Analytics(expression), BillingSnapshot).Diagnostics.Should().BeEmpty();
    }

    [Fact]
    public void ARecordsTable_IsNotWarned_ButAPartOfANameBesideIt_Is() {
        const string record =
            """

            namespace Acme.Analytics {
                [Elarion.Sql.SqlRecord("totals")]
                public sealed partial record TotalRow(long Id) {
                    // What the SQL generator writes for the record, which this test does not run.
                    public static string Table => "totals";
                }
            }

            """;

        // The generated Table of a record is a whole name the build knows from the record itself.
        RunLocal(Analytics("$\"SELECT * FROM {TotalRow.Table} WHERE id = 1\"") + record, BillingSnapshot)
            .Diagnostics.Should().BeEmpty();
        Incomplete(RunLocal(Analytics("$\"SELECT * FROM {TotalRow.Table}_old\"") + record, BillingSnapshot))
            .GetMessage(CultureInfo.InvariantCulture).Should().Contain("'{…}_old'");
    }

    [Fact]
    public void CodeInNoModule_IsNotWarned() {
        var source = Usings + Billing +
                     """
                     namespace Acme.Tools {
                         internal static class Queries {
                             private const string Schema = "billing";
                             public static readonly string Sql = $"SELECT * FROM billing.{Schema}";
                             public static readonly string Other = "SELECT * FROM " + Schema;
                         }
                     }
                     """;

        RunLocal(source, BillingSnapshot).Diagnostics.Should().BeEmpty();
    }

    [Fact]
    public void AMigrationScriptOfNoModule_IsNotWarned() {
        RunLocal(Analytics("\"SELECT 1\""), BillingSnapshot,
                new InMemoryText("/proj/Tools/Migrations/V1__tools.sql", "SELECT * FROM billing.%I;"))
            .Diagnostics.Should().BeEmpty();
    }

    [Fact]
    public void ATextThatCompletesSeveralNames_IsWarnedOnce_AtItsFirst() {
        var run = RunLocal(Analytics(
            "$\"SELECT * FROM billing.{Schema} a JOIN {Schema}.payments p ON true JOIN billing.payments_{Schema} q ON true\""),
            BillingSnapshot);

        Incomplete(run).GetMessage(CultureInfo.InvariantCulture).Should().Contain("'billing.{…}'");
    }

    [Fact]
    public void AMigrationScriptThatCompletesSeveralNames_IsWarnedOnce_AtItsFirst() {
        var run = RunLocal(Analytics("\"SELECT 1\""), BillingSnapshot,
            new InMemoryText(AnalyticsScript, "SELECT * FROM billing.%I;\nDELETE FROM ${schema}.payments;"));

        Incomplete(run).Location.GetLineSpan().StartLinePosition.Line.Should().Be(0);
    }

    [Fact]
    public void TheWarning_IsReportedBesideTheReadsTheBuildCanRead() {
        var run = RunLocal(Analytics("$\"SELECT * FROM billing.payments p JOIN billing.{Schema} x ON true\""), BillingSnapshot);

        run.Diagnostics.Select(d => d.Id).Should().BeEquivalentTo(["ELMOD020", "ELMOD035"]);
    }

    [Fact]
    public void TheWarning_StaysOneUnderTreatWarningsAsErrors() {
        var targets = XDocument.Load(Path.Combine(FindRepositoryRoot(), "src", "Elarion", "buildTransitive", "Elarion.targets"));

        var notAsErrors = targets.Descendants().Where(e => e.Name.LocalName == "WarningsNotAsErrors")
            .SelectMany(e => e.Value.Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries));
        notAsErrors.Should().Contain("ELMOD035", "the package's targets keep it a warning for every application");
        Incomplete(RunLocal(Analytics("$\"SELECT * FROM billing.{Schema}\""), BillingSnapshot))
            .Descriptor.DefaultSeverity.Should().Be(DiagnosticSeverity.Warning);
    }

    [Fact]
    public void APragmaAroundTheText_SuppressesTheWarning() {
        var expression = "$\"SELECT * FROM billing.payments_{Schema}\"";
        var suppressed = Analytics(expression).Replace(
            "        public static readonly string Sql = ",
            "#pragma warning disable ELMOD035 // the module's own table per period\n" +
            "        public static readonly string Sql = ", StringComparison.Ordinal);

        Unsuppressed(RunLocal(Analytics(expression), BillingSnapshot)).Should().ContainSingle(d => d.Id == "ELMOD035");
        var run = RunLocal(suppressed, BillingSnapshot);
        Incomplete(run).IsSuppressed.Should().BeTrue("the pragma stands around the text");
        Unsuppressed(run).Should().BeEmpty();
    }

    [Fact]
    public void CodeOfAModulePart_IsWarnedAsTheModulesCode() {
        var source = Usings + "[assembly: ModulePart(\"Analytics\")]\n" +
                     """
                     namespace Acme.Tools {
                         internal static class Queries {
                             private const string Schema = "billing";
                             public static readonly string Sql = $"SELECT * FROM billing.{Schema}";
                         }
                     }
                     """;

        Incomplete(RunLocal(source, BillingSnapshot)).GetMessage(CultureInfo.InvariantCulture).Should()
            .Contain("Module 'Analytics' completes the relation name 'billing.{…}'");
    }

    private static IEnumerable<Diagnostic> Unsuppressed(LocalRun run) {
        return run.Diagnostics.Where(d => !d.IsSuppressed);
    }

    private static int Line(string source, string marker) {
        return source[..source.IndexOf(marker, StringComparison.Ordinal)].Count(c => c == '\n');
    }

    private static string FindRepositoryRoot() {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent) {
            if (File.Exists(Path.Combine(directory.FullName, "Elarion.slnx")))
                return directory.FullName;
        }

        throw new InvalidOperationException("Could not find the repository root.");
    }
}
