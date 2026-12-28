using System.ComponentModel;
using Billing.Application.Domain;
using Billing.Application.Modules.Invoicing.Events;
using Billing.Application.Modules.Invoicing.Objects;
using Billing.Application.Modules.Invoicing.Workflows;
using Elarion.Abstractions;
using Elarion.Abstractions.Coordination;
using Elarion.Abstractions.DurableObjects;
using Elarion.Abstractions.Identity;
using Elarion.Abstractions.Webhooks;
using Elarion.Abstractions.Workflows;
using Elarion.Sql;

namespace Billing.Application.Modules.Invoicing.Handlers;

/// <summary>
/// Records that the client paid an invoice. For an overdue invoice it also ends the invoice's dunning run, by its key,
/// and tells the client's durable object that the invoice is no longer overdue. The servers that asked for it get the
/// webhook <c>invoice.paid</c>. All of it commits in the command's transaction, or none does: a payment never leaves a
/// reminder on its way, nor a client counted as behind, and nobody outside hears of one that was rolled back. Requires
/// the <c>invoices.recordPayment</c> permission (ADR-0141).
/// </summary>
[Operation("invoices.recordPayment")]
[Description("Records that the client paid an invoice, which ends its reminders.")]
public sealed class RecordPayment(
    ISqlSession db,
    ICurrentUser user,
    IWorkflows workflows,
    IDurableObjects objects,
    IWebhookPublisher webhooks,
    TimeProvider clock
) : IHandler<RecordPayment.Command, Result<RecordPayment.Response, InvoiceNotFound>> {
    public sealed record Command(Guid InvoiceId) : ICommand;

    /// <param name="Status">The invoice's status after the call: <c>Paid</c>, or the status that cannot be paid.</param>
    public sealed record Response(string Status);

    public async ValueTask<Result<Response, InvoiceNotFound>> HandleAsync(Command command, CancellationToken ct) {
        // Held until the command commits, so the overdue job cannot flag the invoice while it is being paid.
        var invoice = await db.FindAsync(Invoice.ByKey(command.InvoiceId), RowLockMode.NoKeyUpdate, ct);
        if (invoice is null || invoice.OwnerId != user.UserId) return new InvoiceNotFound(command.InvoiceId);
        if (invoice.Status is not (InvoiceStatus.Sent or InvoiceStatus.Overdue or InvoiceStatus.InCollections))
            return new Response(invoice.Status.ToString()); // a draft, a cancelled invoice, or paid already

        await db.UpdateAsync(Invoice.ByKey(invoice.Id), [Invoice.Set.Status(InvoiceStatus.Paid)], ct);
        var paidAt = clock.GetUtcNow();
        await webhooks.PublishAsync(new InvoicePaidWebhook {
            InvoiceId = invoice.Id, Number = invoice.Number, AmountCents = invoice.AmountCents, Currency = invoice.Currency, PaidAt = paidAt
        }, ct);
        if (invoice.Status is InvoiceStatus.Overdue or InvoiceStatus.InCollections) {
            // The run waits for this signal; a run that has ended, or none, keeps nothing.
            await workflows.SignalAsync(InvoiceDunning.Paid, InvoiceDunning.KeyOf(invoice.Id),
                new InvoiceDunning.Payment(paidAt), ct);
            var settled = await objects.Get<IClientDunning>(invoice.ClientId).InvoiceSettledAsync(invoice.Id, ct);
            if (!settled.IsSuccess) return settled.Error;
        }

        return new Response(nameof(InvoiceStatus.Paid));
    }
}
