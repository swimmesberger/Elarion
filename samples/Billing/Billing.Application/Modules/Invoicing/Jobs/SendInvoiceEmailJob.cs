using Billing.Application.Domain;
using Billing.Application.Modules.Invoicing.Services;
using Elarion.Abstractions.Scheduling;
using Elarion.Sql;

namespace Billing.Application.Modules.Invoicing.Jobs;

public sealed record SendInvoiceEmailPayload {
    public required Guid InvoiceId { get; init; }
}

/// <summary>A runtime job enqueued on demand with a typed payload. Loads the invoice, sends the email,
/// and marks it <c>Sent</c>. The no-op-if-not-<c>Draft</c> guard makes it idempotent, which matters
/// because deferred retry may run a fresh attempt after a transient failure.</summary>
[ScheduledJob("invoicing.sendInvoiceEmail")]
public sealed class SendInvoiceEmailJob(
    ISqlSession db,
    IInvoiceEmailSender email,
    TimeProvider clock
) : IScheduledJob<SendInvoiceEmailPayload> {
    public async ValueTask ExecuteAsync(
        SendInvoiceEmailPayload payload, IScheduledJobContext context, CancellationToken ct) {
        var invoice = await db.FindAsync(Invoice.ByKey(payload.InvoiceId), ct);
        if (invoice is null ||
            invoice.Status != InvoiceStatus.Draft) return; // already sent, or rolled back — nothing to do

        var client = await db.FindAsync(Client.ByKey(invoice.ClientId), ct)
                     ?? throw new InvalidOperationException($"Invoice {invoice.Number} has no client.");
        await email.SendAsync(new InvoiceEmail {
            To = client.Email,
            InvoiceNumber = invoice.Number,
            AmountCents = invoice.AmountCents,
            Currency = invoice.Currency
        }, ct);

        // A job has no pipeline transaction: this update of two columns commits on its own.
        await db.UpdateAsync(
            Invoice.ByKey(invoice.Id),
            [Invoice.Set.Status(InvoiceStatus.Sent), Invoice.Set.SentAt(clock.GetUtcNow())],
            ct);
    }
}
