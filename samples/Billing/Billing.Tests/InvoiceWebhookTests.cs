using AwesomeAssertions;
using Billing.Application.Domain;
using Billing.Application.Modules.Invoicing.Handlers;
using Elarion.Sql;
using Elarion.Testing.Sql;
using Xunit;

namespace Billing.Tests;

/// <summary>
/// A payment is an event for the servers of other companies (spec 0159): it commits with the payment. Against real PostgreSQL; the tests skip
/// without a container runtime.
/// </summary>
[Trait("Category", "Integration")]
public sealed class InvoiceWebhookTests(BillingHost host) : IClassFixture<BillingHost> {
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Spec0159_SC001_APayment_IsPublishedOnce_WithWhatAReceiverMayKnow() {
        host.SkipWhenUnavailable();
        await using var scope = await host.BeginScopeAsync(BillingHost.Admin, cancellationToken: Ct);
        var db = scope.GetRequiredService<ISqlSession>();
        var now = DateTimeOffset.UtcNow;
        var client = await TestData.InsertClientAsync(db, "C-000001", ClientTier.Free, now, Ct);
        var invoice = await TestData.InsertInvoiceAsync(db, client, "I-000001", InvoiceStatus.Sent, DateOnly.FromDateTime(now.UtcDateTime), now, Ct);
        (await PayAsync(scope, invoice)).Should().Be("Paid");
        (await PayAsync(scope, invoice)).Should().Be("Paid");

        var paid = (await scope.Webhooks.ListAsync("invoice.paid", Ct)).Should().ContainSingle().Subject;
        paid.Data.GetProperty("invoiceId").GetGuid().Should().Be(invoice);
        paid.Data.EnumerateObject().Select(static member => member.Name).Should()
            .Equal("invoiceId", "number", "amountCents", "currency", "paidAt");
    }

    private static async Task<string> PayAsync(ElarionTestScope scope, Guid invoice) {
        var paid = await scope.SendAsync<RecordPayment.Command, RecordPayment.Response>(new RecordPayment.Command(invoice), Ct);
        paid.IsSuccess.Should().BeTrue();
        return paid.Value.Status;
    }
}
