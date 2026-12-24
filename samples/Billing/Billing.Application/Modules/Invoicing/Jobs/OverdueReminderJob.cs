using Billing.Application.Domain;
using Billing.Application.Modules.Invoicing.Events;
using Billing.Application.Modules.Invoicing.Objects;
using Billing.Application.Modules.Invoicing.Workflows;
using Elarion.Abstractions;
using Elarion.Abstractions.DurableObjects;
using Elarion.Abstractions.Jobs;
using Elarion.Abstractions.Messaging;
using Elarion.Abstractions.Workflows;
using Elarion.Sql;
using Microsoft.Extensions.Logging;

namespace Billing.Application.Modules.Invoicing.Jobs;

/// <summary>A job on a schedule that flags sent-but-unpaid invoices as overdue every morning: once for the whole
/// application, however many nodes run, and again after a crash, as a job is. The cron expression is a configuration
/// placeholder, so operators retune the time without a redeploy.</summary>
/// <remarks>
/// For each invoice it flags, three things happen in the job's one transaction, so they commit together or not at all:
/// the <see cref="InvoiceOverdue"/> integration event announces the fact to whoever reacts to it; a run of
/// <see cref="InvoiceDunning"/> starts the invoice's reminders over the coming weeks; and the client's
/// <see cref="ClientDunning"/> object counts it, and escalates the client once when too many are overdue.
/// </remarks>
[Job("invoicing.overdueReminders")]
[Schedule(Cron = "${Invoicing:OverdueCron:-0 0 8 * * *}", TimeZone = "Europe/Vienna")]
public sealed partial class OverdueReminderJob(
    ISqlSession db,
    IIntegrationEventBus integrationEvents,
    IWorkflows workflows,
    IDurableObjects objects,
    TimeProvider clock,
    ILogger<OverdueReminderJob> logger
) : IHandler<OverdueReminderJob.Command> {
    /// <summary>The schedule creates it without a value; a run flags what is overdue when it runs.</summary>
    public sealed record Command : ICommand;

    public async ValueTask<Result> HandleAsync(Command command, CancellationToken ct) {
        var today = DateOnly.FromDateTime(clock.GetUtcNow().UtcDateTime);
        // The job runs in the transaction of its command, on the scope's SQL session, which the events, the workflow store
        // and the durable objects write on too: a failed attempt leaves none of it for the next one.
        var overdue = await LockDueAsync(db, InvoiceStatus.Sent, today, ct);
        if (overdue.Count == 0) return Result.Success();

        await db.UpdateManyAsync(
            Invoice.ByKeys(overdue.ConvertAll(static invoice => invoice.Id)),
            [Invoice.Set.Status(InvoiceStatus.Overdue)],
            ct);

        foreach (var invoice in overdue) {
            // The fact, delivered after the commit to every module that reacts to it (OverdueNotice stamps the notice).
            await integrationEvents.PublishAsync(new InvoiceOverdue(invoice.Id, invoice.ClientId), ct);

            // The process of this invoice: reminders and waits over weeks, one run per invoice.
            await workflows.StartAsync<InvoiceDunning, InvoiceDunning.Input>(
                new InvoiceDunning.Input(invoice.Id), InvoiceDunning.KeyOf(invoice.Id), ct);

            // The rule across the client's invoices, decided one call at a time per client, in this transaction.
            var counted = await objects.Get<IClientDunning>(invoice.ClientId).InvoiceOverdueAsync(invoice.Id, ct);
            if (!counted.IsSuccess) return counted.Error;
        }

        logger.LogInformation("Flagged {Count} invoices as overdue", overdue.Count);
        return Result.Success();
    }

    // Locks the invoices it flags. The job's name is its key, so two of its runs never overlap; the lock still keeps an
    // invoice that another command changes meanwhile, such as a payment, from being flagged, and announced, twice.
    [SqlQuery("""
        SELECT id, owner_id, client_id, number, amount_cents, currency, status, due_date, created_at, sent_at, overdue_notice_sent_at
        FROM invoices WHERE status = @status AND due_date < @today FOR UPDATE
        """)]
    private static partial Task<List<Invoice>> LockDueAsync(
        ISqlStatementSession db, InvoiceStatus status, DateOnly today, CancellationToken ct);
}
