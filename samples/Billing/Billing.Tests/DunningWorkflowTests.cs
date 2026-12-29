using AwesomeAssertions;
using Billing.Application.Domain;
using Billing.Application.Modules.Invoicing.Handlers;
using Billing.Application.Modules.Invoicing.Jobs;
using Billing.Application.Modules.Invoicing.Workflows;
using Elarion.Abstractions;
using Elarion.Abstractions.Workflows;
using Elarion.Sql;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Billing.Tests;

/// <summary>
/// The dunning of an overdue invoice is a workflow (<see cref="InvoiceDunning"/>): a reminder, a wait for the payment, a
/// second reminder, a shorter wait, then the handover to collections; a payment ends it at any wait. The test moves the
/// host's clock over the weeks. Against real PostgreSQL; the tests skip without a container runtime.
/// </summary>
[Trait("Category", "Integration")]
public sealed class DunningWorkflowTests(BillingHostOnATestClock host) : IClassFixture<BillingHostOnATestClock> {
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task AnInvoiceNobodyPays_IsRemindedTwice_ThenHandedOverAfterTheDeadlines() {
        host.SkipWhenUnavailable();
        var invoice = await FlagAnOverdueInvoiceAsync("I-000001");

        await host.Workflows.RunDueAsync(Ct);
        (await RemindersOfAsync("I-000001")).Should().Equal(1);
        (await host.Mail.ListAsync(Ct)).Single(static mail => mail.Content.Subject.Contains("I-000001", StringComparison.Ordinal))
            .Content.Text.Should().EndWith("Thank you for your payment.\n\nBilling\n", "the setting has its default");
        (await RunAsync(invoice)).State.Should().Be(WorkflowRunState.Running);

        await host.Workflows.AdvanceAsync(InvoiceDunning.FirstWait - TimeSpan.FromMinutes(1), Ct);
        (await RemindersOfAsync("I-000001")).Should().Equal([1], "the first wait has not ended");

        await host.Workflows.AdvanceAsync(TimeSpan.FromMinutes(1), Ct);
        (await RemindersOfAsync("I-000001")).Should().Equal(1, 2);
        host.Agency.HandOvers.Should().NotContain(c => c.InvoiceId == invoice);

        await host.Workflows.AdvanceAsync(InvoiceDunning.SecondWait, Ct);
        var run = await RunAsync(invoice);
        run.State.Should().Be(WorkflowRunState.Succeeded);
        run.Steps.Select(static s => s.Name).Should().Equal(
            "reminder-1", "@signal:paid#1", "reminder-2", "@signal:paid#2", "hand-over");
        host.Agency.HandOvers.Should().ContainSingle(c => c.InvoiceId == invoice);
        (await StatusAsync(invoice)).Should().Be(InvoiceStatus.InCollections);
    }

    [Fact]
    public async Task APayment_EndsTheRunAtItsWait_AndNothingMoreIsSent() {
        host.SkipWhenUnavailable();
        var invoice = await FlagAnOverdueInvoiceAsync("I-000002");
        await host.Workflows.RunDueAsync(Ct);
        (await RemindersOfAsync("I-000002")).Should().Equal(1);

        var paid = await host.RunInScopeAsync((services, ct) => services.GetRequiredService<IHandlerSender>()
            .SendAsync<RecordPayment.Command, RecordPayment.Response>(new RecordPayment.Command(invoice), ct).AsTask(),
            BillingHost.Admin, Ct);
        await host.Workflows.RunDueAsync(Ct);

        paid.IsSuccess.Should().BeTrue();
        (await RunAsync(invoice)).State.Should().Be(WorkflowRunState.Succeeded);
        await host.Workflows.AdvanceAsync(InvoiceDunning.FirstWait + InvoiceDunning.SecondWait, Ct);
        (await RemindersOfAsync("I-000002")).Should().Equal([1], "the run ended with the payment");
        host.Agency.HandOvers.Should().NotContain(c => c.InvoiceId == invoice);
        (await StatusAsync(invoice)).Should().Be(InvoiceStatus.Paid);
    }

    [Fact]
    public async Task AReminderThatRunsTwice_IsSentOnce() {
        host.SkipWhenUnavailable();
        await host.ResetAsync(Ct);
        var invoice = await host.RunInScopeAsync(async (services, ct) => {
            var db = services.GetRequiredService<ISqlSession>();
            var now = host.Clock.GetUtcNow();
            var client = await TestData.InsertClientAsync(db, "C-000003", ClientTier.Free, now, ct);
            return await TestData.InsertInvoiceAsync(db, client, "I-000003", InvoiceStatus.Overdue,
                DateOnly.FromDateTime(now.UtcDateTime).AddDays(-1), now, ct);
        }, BillingHost.Admin, Ct);

        // As a second attempt would, after a crash between the mail and the end of the first.
        for (var attempt = 0; attempt < 2; attempt++)
            await host.RunInScopeAsync((services, ct) => TestData.RunJobAsync(
                services.GetRequiredService<IHandlerSender>(), new SendPaymentReminder.Command(invoice, 1), ct),
                BillingHost.Admin, Ct);

        (await RemindersOfAsync("I-000003")).Should().Equal(1);
    }

    // A sent invoice whose due date passed, flagged by the morning's overdue job, which starts its run.
    private async Task<Guid> FlagAnOverdueInvoiceAsync(string number) {
        await host.ResetAsync(Ct);
        var invoice = await host.RunInScopeAsync(async (services, ct) => {
            var db = services.GetRequiredService<ISqlSession>();
            var now = host.Clock.GetUtcNow();
            var client = await TestData.InsertClientAsync(db, "C-" + number[2..], ClientTier.Free, now, ct);
            return await TestData.InsertInvoiceAsync(db, client, number, InvoiceStatus.Sent,
                DateOnly.FromDateTime(now.UtcDateTime).AddDays(-1), now, ct);
        }, BillingHost.Admin, Ct);
        var flagged = await host.RunInScopeAsync((services, ct) => TestData.RunJobAsync(
            services.GetRequiredService<IHandlerSender>(), new OverdueReminderJob.Command(), ct), BillingHost.Admin, Ct);
        flagged.IsSuccess.Should().BeTrue();
        return invoice;
    }

    // Which reminders of the invoice the client got, oldest first, read from their subjects.
    private async Task<int[]> RemindersOfAsync(string invoiceNumber) {
        return [.. (await host.Mail.ListAsync(Ct)).Select(static mail => mail.Content.Subject)
            .Where(subject => subject.StartsWith("Reminder ", StringComparison.Ordinal) && subject.EndsWith(invoiceNumber, StringComparison.Ordinal))
            .Select(static subject => subject["Reminder ".Length] - '0').Order()];
    }

    private async Task<WorkflowRunInfo> RunAsync(Guid invoice) {
        return await host.Workflows.FindAsync<InvoiceDunning>(InvoiceDunning.KeyOf(invoice), Ct)
               ?? throw new InvalidOperationException($"The invoice {invoice} has no dunning run.");
    }

    private async Task<InvoiceStatus?> StatusAsync(Guid invoice) {
        return await host.RunInScopeAsync((services, ct) =>
            TestData.StatusAsync(services.GetRequiredService<ISqlSession>(), invoice, ct), cancellationToken: Ct);
    }
}
