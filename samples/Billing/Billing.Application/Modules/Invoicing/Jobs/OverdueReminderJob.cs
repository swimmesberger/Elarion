using Billing.Application.Domain;
using Billing.Application.Modules.Invoicing.Events;
using Elarion.Abstractions.Messaging;
using Elarion.Abstractions.Pipeline;
using Elarion.Abstractions.Resilience;
using Elarion.Abstractions.Scheduling;
using Elarion.Sql;
using Microsoft.Extensions.Logging;

namespace Billing.Application.Modules.Invoicing.Jobs;

/// <summary>A recurring job that flags sent-but-unpaid invoices as overdue every morning. Uses inline
/// resilience (<c>[Resilient]</c>) — short, idempotent work where one occurrence owns its retries —
/// and config placeholders so operators can retune the schedule without a redeploy. Each newly-overdue
/// invoice is announced as an <see cref="InvoiceOverdue"/> integration event so the per-client
/// <see cref="Actors.ClientDunningActor"/> can coordinate escalation.</summary>
public sealed partial class OverdueReminderJob(
    ISqlSession db,
    IUnitOfWork unitOfWork,
    IIntegrationEventBus integrationEvents,
    TimeProvider clock,
    ILogger<OverdueReminderJob> logger
) {
    [Resilient(InvoiceEmailPolicy.Name)]
    [ScheduledJob(
        "invoicing.overdueReminders",
        Cron = "${Invoicing:OverdueCron:-0 0 8 * * *}",
        TimeZone = "Europe/Vienna",
        Enabled = "${Modules:Invoicing:Enabled:-true}")]
    public async ValueTask RunAsync(CancellationToken ct) {
        var today = DateOnly.FromDateTime(clock.GetUtcNow().UtcDateTime);
        // A job has no pipeline transaction, and the status change and its events must commit together: the job opens
        // a unit of work on its scope's SQL session, which the outbox writes on too.
        await using var transaction = await unitOfWork.BeginAsync(UnitOfWorkOptions.Default, ct);

        var overdue = await LockDueAsync(db, InvoiceStatus.Sent, today, ct);
        if (overdue.Count == 0) return;

        await db.UpdateManyAsync(
            Invoice.ByKeys(overdue.ConvertAll(static invoice => invoice.Id)),
            [Invoice.Set.Status(InvoiceStatus.Overdue)],
            ct);

        foreach (var invoice in overdue)
            // Delivered after the status change commits. The per-client dunning actor consumes it via
            // [ConsumeEvent] (ADR-0046).
            await integrationEvents.PublishAsync(new InvoiceOverdue(invoice.Id, invoice.ClientId), ct);

        await transaction.CommitAsync(ct);
        logger.LogInformation("Flagged {Count} invoices as overdue", overdue.Count);
    }

    // Locks the invoices it flags, so two instances running the job never flag (and announce) one twice.
    [SqlQuery("""
        SELECT id, owner_id, client_id, number, amount_cents, currency, status, due_date, created_at, sent_at, overdue_notice_sent_at
        FROM invoices WHERE status = @status AND due_date < @today FOR UPDATE
        """)]
    private static partial Task<List<Invoice>> LockDueAsync(
        ISqlStatementSession db, InvoiceStatus status, DateOnly today, CancellationToken ct);
}
