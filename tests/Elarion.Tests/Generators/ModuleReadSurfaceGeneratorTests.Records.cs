using System.Globalization;
using AwesomeAssertions;
using Xunit;

namespace Elarion.Tests.Generators;

/// <summary>
/// The table of a <c>[SqlRecord]</c> in another type's SQL text (<c>{Record.Table}</c>): the build knows the name, so it
/// checks it as the same name written out (spec 0089, FR-019), the use the text's module's, read or written as the
/// statement says; a record whose table the build cannot read is a name the code completes (<c>ELMOD035</c>) unless it is
/// the module's own. And each text is read once, also where a concatenation holds another in parentheses.
/// </summary>
public sealed partial class ModuleReadSurfaceGeneratorTests {
    // Records of Billing, with the Table the SQL generator writes for each, which these tests do not run.
    private const string BillingRecords =
        """

        namespace Acme.Billing {
            [Elarion.Sql.SqlRecord("billing.payments")]
            public sealed partial record PaymentRow(long Id) {
                public static string Table => "billing.payments";
            }

            [Elarion.Sql.SqlRecord("billing.invoices")]
            public sealed partial record InvoiceRow(long Id) {
                public static string Table => "billing.invoices";
            }

            [Elarion.Sql.SqlRecord]
            public sealed partial record Ledger(long Id) {
                public static string Table => "ledger";
            }
        }

        """;

    [Fact]
    public void AnotherModulesPrivateTable_ThroughItsRecord_IsReportedForARead() {
        var run = RunLocal(Analytics("$\"SELECT * FROM {Acme.Billing.PaymentRow.Table} WHERE id = 1\"") + BillingRecords);

        run.Diagnostics.Should().ContainSingle().Which.GetMessage(CultureInfo.InvariantCulture).Should()
            .Contain("Module 'Analytics' reads 'billing.payments', which module 'Billing' keeps private");
    }

    [Theory]
    [InlineData("$\"INSERT INTO {Acme.Billing.InvoiceRow.Table} (id) VALUES (1)\"")]
    [InlineData("$\"UPDATE {Acme.Billing.PaymentRow.Table} SET paid = true\"")]
    [InlineData("\"DELETE FROM \" + Acme.Billing.PaymentRow.Table + \" WHERE id = 1\"")]
    public void AnotherModulesTable_ThroughItsRecord_IsReportedForAWrite(string expression) {
        var run = RunLocal(Analytics(expression) + BillingRecords);

        var diagnostic = run.Diagnostics.Should().ContainSingle().Subject;
        diagnostic.Id.Should().Be("ELMOD021");
        diagnostic.GetMessage(CultureInfo.InvariantCulture).Should().Contain("Module 'Analytics' writes 'billing.");
    }

    [Theory]
    [InlineData("$\"SELECT * FROM {Acme.Billing.InvoiceRow.Table} i WHERE i.id = 1\"")]
    [InlineData("\"SELECT * FROM \" + Acme.Billing.InvoiceRow.Table")]
    public void AnotherModulesReadSurface_ThroughItsRecord_IsAllowedForARead(string expression) {
        RunLocal(Analytics(expression) + BillingRecords).Diagnostics.Should().BeEmpty();
    }

    [Fact]
    public void ARecordFromAReferencedModule_IsCheckedAsItsTableWrittenOut() {
        var billing = Image(Usings + Billing + BillingRecords, "Acme.Billing");

        var run = RunLocal(
            Usings +
            """
            namespace Acme.Analytics {
                [AppModule("Analytics", Schema = "analytics")]
                public static partial class AnalyticsModule { }

                internal sealed class Queries {
                    public static readonly string Sql = $"SELECT * FROM {Acme.Billing.PaymentRow.Table}";
                }
            }
            """, [billing]);

        run.Diagnostics.Should().ContainSingle(d => d.Id == "ELMOD020").Which.GetMessage(CultureInfo.InvariantCulture)
            .Should().Contain("'billing.payments'");
    }

    [Fact]
    public void TheModulesOwnRecord_StaysSilent() {
        const string records =
            """

            namespace Acme.Analytics {
                [Elarion.Sql.SqlRecord("analytics.totals")]
                public sealed partial record TotalRow(long Id) {
                    public static string Table => "analytics.totals";
                }

                [Elarion.Sql.SqlRecord]
                public sealed partial record Tally(long Id) {
                    public static string Table => "tally";
                }
            }

            """;

        RunLocal(Analytics("$\"INSERT INTO {TotalRow.Table} (id) SELECT id FROM {Tally.Table}\"") + records)
            .Diagnostics.Should().BeEmpty();
    }

    [Fact]
    public void AnotherModulesRecord_WhoseTableTheBuildCannotRead_IsANameTheCodeCompletes() {
        var run = RunLocal(Analytics("$\"SELECT * FROM {Acme.Billing.Ledger.Table}\"") + BillingRecords);

        Incomplete(run).GetMessage(CultureInfo.InvariantCulture).Should()
            .Contain("Module 'Analytics' completes the relation name '{…}' at run time");
    }

    [Fact]
    public void AConcatenationInParentheses_IsReadOnceAsPartOfItsText() {
        var run = RunLocal(Analytics(
            "\"SELECT * FROM billing.invoices i WHERE i.id IN \" + " +
            "(\"(SELECT p.id FROM billing.payments_\" + Schema + \" p)\")"), BillingSnapshot);

        Incomplete(run).GetMessage(CultureInfo.InvariantCulture).Should().Contain("'billing.payments_{…}'");
    }

    [Fact]
    public void AConcatenationInParentheses_ReportsItsReadOnce() {
        var run = RunLocal(Analytics(
            "\"SELECT * FROM billing.invoices i WHERE i.id IN \" + (\"(SELECT p.id FROM billing.payments p)\")"));

        run.Diagnostics.Should().ContainSingle(d => d.Id == "ELMOD020");
    }

    [Fact]
    public void TheAnalyzerAndTheReadGenerator_PlaceANestedModuleTypesCode_InTheSameModule() {
        var source = Usings + Billing +
                     """
                     namespace Acme.Analytics {
                         public static class Composition {
                             [AppModule("Analytics", Schema = "analytics")]
                             public static partial class AnalyticsModule { }
                         }

                         internal sealed class Queries {
                             private const string Schema = "billing";
                             public static readonly string Sql =
                                 $"SELECT * FROM billing.payments p JOIN billing.{Schema} x ON true";
                         }
                     }
                     """;

        var run = RunLocal(source, BillingSnapshot);

        run.Diagnostics.Select(d => d.Id).Should().BeEquivalentTo(["ELMOD020", "ELMOD035"]);
        run.Diagnostics.Should().AllSatisfy(d =>
            d.GetMessage(CultureInfo.InvariantCulture).Should().StartWith("Module 'Analytics'"));
    }

    [Fact]
    public void TheAnalyzerAndTheReadGenerator_PlaceAModulePartsCode_InThePart_UnderARootNamespace() {
        // The part's code sits outside the root namespace ("Acme" in these tests), as a part's code may.
        var source = Usings + "[assembly: ModulePart(\"Analytics\")]\n" +
                     """
                     namespace Tools {
                         internal static class Queries {
                             private const string Schema = "billing";
                             public static readonly string Sql =
                                 $"SELECT * FROM billing.payments p JOIN billing.{Schema} x ON true";
                         }
                     }
                     """;

        var run = RunLocal(source, [Image(Usings + Billing, "Acme.Billing")]);

        run.Diagnostics.Select(d => d.Id).Should().BeEquivalentTo(["ELMOD020", "ELMOD035"]);
        run.Diagnostics.Should().AllSatisfy(d =>
            d.GetMessage(CultureInfo.InvariantCulture).Should().StartWith("Module 'Analytics'"));
    }
}
