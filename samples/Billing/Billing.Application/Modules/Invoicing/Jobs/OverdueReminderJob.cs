using Billing.Application.Domain;
using Billing.Application.Modules.Invoicing.Events;
using Elarion.Abstractions;
using Elarion.Abstractions.Jobs;
using Elarion.Abstractions.Messaging;
using Elarion.Sql;
using Microsoft.Extensions.Logging;

namespace Billing.Application.Modules.Invoicing.Jobs;

/// <summary>A job on a schedule that flags sent-but-unpaid invoices as overdue every morning: once for the whole
/// application, however many nodes run, and again after a crash, as a job is. The cron expression is a configuration
/// placeholder, so operators retune the time without a redeploy. Each newly-overdue invoice is announced as an
/// <see cref="InvoiceOverdue"/> integration event so the per-client <see cref="Actors.ClientDunningActor"/> can coordinate
/// escalation.</summary>
[Job("invoicing.overdueReminders")]
[Schedule(Cron = "${Invoicing:OverdueCron:-0 0 8 * * *}", TimeZone = "Europe/Vienna")]
public sealed partial class OverdueReminderJob(
    ISqlSession db,
    IIntegrationEventBus integrationEvents,
    TimeProvider clock,
    ILogger<OverdueReminderJob> logger
) : IHandler<OverdueReminderJob.Command> {
    /// <summary>The schedule creates it without a value; a run flags what is overdue when it runs.</summary>
    public sealed record Command : ICommand;

    public async ValueTask<Result> HandleAsync(Command command, CancellationToken ct) {
        var today = DateOnly.FromDateTime(clock.GetUtcNow().UtcDateTime);
        // The job runs in the transaction of its command, on the scope's SQL session, which the outbox writes on too: the
        // status change and its events commit together, or a failed attempt leaves neither for the next one.
        var overdue = await LockDueAsync(db, InvoiceStatus.Sent, today, ct);
        if (overdue.Count == 0) return Result.Success();

        await db.UpdateManyAsync(
            Invoice.ByKeys(overdue.ConvertAll(static invoice => invoice.Id)),
            [Invoice.Set.Status(InvoiceStatus.Overdue)],
            ct);

        foreach (var invoice in overdue)
            // Delivered after the status change commits. The per-client dunning actor consumes it via
            // [ConsumeEvent] (ADR-0046).
            await integrationEvents.PublishAsync(new InvoiceOverdue(invoice.Id, invoice.ClientId), ct);

        logger.LogInformation("Flagged {Count} invoices as overdue", overdue.Count);
        return Result.Success();
    }

    // Locks the invoices it flags. The job's name is its key, so two of its runs never overlap; the lock still keeps an
    // invoice that another command changes meanwhile from being flagged, and announced, twice.
    [SqlQuery("""
        SELECT id, owner_id, client_id, number, amount_cents, currency, status, due_date, created_at, sent_at, overdue_notice_sent_at
        FROM invoices WHERE status = @status AND due_date < @today FOR UPDATE
        """)]
    private static partial Task<List<Invoice>> LockDueAsync(
        ISqlStatementSession db, InvoiceStatus status, DateOnly today, CancellationToken ct);
}
