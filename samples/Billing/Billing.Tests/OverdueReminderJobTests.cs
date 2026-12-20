using AwesomeAssertions;
using Billing.Application.Domain;
using Billing.Application.Modules.Invoicing.Events;
using Billing.Application.Modules.Invoicing.Jobs;
using Elarion.Abstractions;
using Elarion.Abstractions.Results;
using Elarion.Sql;
using Xunit;

namespace Billing.Tests;

/// <summary>
/// The morning's overdue run is a job on a schedule (spec 0069): a run flags every sent invoice whose due date passed as
/// overdue and announces each through the outbox, in the transaction of its command. Against real PostgreSQL; the tests
/// skip without a container runtime.
/// </summary>
[Trait("Category", "Integration")]
public sealed class OverdueReminderJobTests(BillingHost host) : IClassFixture<BillingHost> {
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task ARun_FlagsTheSentInvoicesPastTheirDueDate_AndAnnouncesEach() {
        host.SkipWhenUnavailable();
        await using var scope = await host.BeginScopeAsync(BillingHost.Admin, Ct);
        var db = scope.GetRequiredService<ISqlSession>();
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var client = Guid.CreateVersion7();
        await db.InsertAsync(new Client {
            Id = client, OwnerId = "test-admin", Number = "C-000001", Name = "Acme Corporation",
            Email = "acme@example.com", CreatedAt = DateTimeOffset.UtcNow
        }, Ct);
        var due = await InsertInvoiceAsync(db, client, "I-000001", InvoiceStatus.Sent, today.AddDays(-1));
        var notYetDue = await InsertInvoiceAsync(db, client, "I-000002", InvoiceStatus.Sent, today.AddDays(1));
        var draft = await InsertInvoiceAsync(db, client, "I-000003", InvoiceStatus.Draft, today.AddDays(-1));

        var run = await TestData.RunJobAsync<OverdueReminderJob.Command, Unit>(
            scope.GetRequiredService<IHandlerSender>(), new OverdueReminderJob.Command(), Ct);

        run.IsSuccess.Should().BeTrue();
        (await StatusAsync(db, due)).Should().Be(InvoiceStatus.Overdue);
        (await StatusAsync(db, notYetDue)).Should().Be(InvoiceStatus.Sent);
        (await StatusAsync(db, draft)).Should().Be(InvoiceStatus.Draft);
        (await db.QueryValueAsync<long>(
                $"SELECT count(*) FROM elarion_outbox_messages WHERE event_type = {typeof(InvoiceOverdue).FullName}", Ct))
            .Should().Be(1, "only the invoice it flagged is announced");
    }

    private static async Task<Guid> InsertInvoiceAsync(ISqlSession db, Guid client, string number, InvoiceStatus status,
        DateOnly dueDate) {
        var id = Guid.CreateVersion7();
        await db.InsertAsync(new Invoice {
            Id = id, OwnerId = "test-admin", ClientId = client, Number = number, AmountCents = 1999, Currency = "EUR",
            Status = status, DueDate = dueDate, CreatedAt = DateTimeOffset.UtcNow
        }, Ct);
        return id;
    }

    private static async Task<InvoiceStatus?> StatusAsync(ISqlSession db, Guid id) {
        return (await db.FindAsync(Invoice.ByKey(id), Ct))?.Status;
    }
}
