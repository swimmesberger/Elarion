using AwesomeAssertions;
using Billing.Application.Domain;
using Billing.Application.Modules.Invoicing.Handlers;
using Elarion.Abstractions.Paging;
using Elarion.Sql;
using Elarion.Testing.Sql;
using Xunit;

namespace Billing.Tests;

/// <summary>
/// <c>invoices.search</c>, which the Invoicing module's search provider asks for the shell's search field (spec 0166, FR-034).
/// Against the migrated database of the host; the tests skip without a container runtime.
/// </summary>
[Trait("Category", "Integration")]
public sealed class SearchInvoicesTests(BillingHost host) : IClassFixture<BillingHost> {
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Spec0166_FR034_APartOfTheNumber_FindsTheAccountsInvoices_TheBestFirst() {
        await using var scope = await InvoicesAsync();

        var page = await SearchAsync(scope, "117");

        page.Items.Select(static hit => (hit.Number, hit.Status)).Should().Equal(("117-2026", "Paid"), ("I-000117", "Overdue"));
        page.Total.Should().Be(2);
    }

    [Fact]
    public async Task Spec0166_FR034_ANumberThatOnlyResemblesTheTypedOne_IsNoHit() {
        await using var scope = await InvoicesAsync();

        var page = await SearchAsync(scope, "I-000171");

        page.Items.Should().BeEmpty();
        page.Similar.Should().BeFalse();
    }

    private async Task<ElarionTestScope> InvoicesAsync() {
        host.SkipWhenUnavailable();
        var scope = await host.BeginScopeAsync(BillingHost.Admin, Ct);
        await scope.GetRequiredService<ISqlSession>().InsertManyAsync([
            Invoice(TestData.Owner, "I-000117", InvoiceStatus.Overdue),
            Invoice(TestData.Owner, "117-2026", InvoiceStatus.Paid),
            Invoice(TestData.Owner, "I-000204", InvoiceStatus.Sent),
            Invoice("other-admin", "I-000117", InvoiceStatus.Sent)
        ], cancellationToken: Ct);
        return scope;
    }

    private static Invoice Invoice(string owner, string number, InvoiceStatus status) {
        return new Invoice {
            Id = Guid.CreateVersion7(), OwnerId = owner, ClientId = Guid.CreateVersion7(), Number = number, AmountCents = 1999,
            Currency = "EUR", Status = status, DueDate = new DateOnly(2026, 12, 28), CreatedAt = DateTimeOffset.UnixEpoch
        };
    }

    private static async Task<SearchPage<InvoiceHit>> SearchAsync(ElarionTestScope scope, string search) {
        var result = await scope.SendAsync<SearchInvoices.Query, SearchPage<InvoiceHit>>(
            new SearchInvoices.Query { Search = search }, Ct);
        result.IsSuccess.Should().BeTrue();
        return result.Value;
    }
}
