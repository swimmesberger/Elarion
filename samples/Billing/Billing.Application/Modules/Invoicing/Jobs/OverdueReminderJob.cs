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
public sealed class OverdueReminderJob(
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

        var overdue = await db.QueryAsync<Invoice>(
            $"{Invoice.Select} WHERE status = {InvoiceStatus.Sent} AND due_date < {today} FOR UPDATE", ct);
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
}
