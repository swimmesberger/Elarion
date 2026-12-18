using Billing.Application.Domain;
using Billing.Application.Modules.Invoicing.Services;
using Elarion.Abstractions;
using Elarion.Abstractions.Jobs;
using Elarion.Abstractions.Pipeline;
using Elarion.Sql;

namespace Billing.Application.Modules.Invoicing.Jobs;

/// <summary>A durable job: <see cref="Handlers.CreateInvoice"/> enqueues its command with the invoice, and a worker of any
/// node sends the email and marks the invoice <c>Sent</c>. A failed send is tried again as
/// <see cref="InvoiceEmailPolicy"/> says.</summary>
[Job("invoicing.sendInvoiceEmail", Retry = InvoiceEmailPolicy.Name)]
// The email leaves the database, where no rollback reaches it: the job runs at least once, and the Draft check below
// makes a run after the invoice was marked Sent do nothing.
[NoTransaction]
public sealed class SendInvoiceEmail(ISqlSession db, IInvoiceEmailSender email, TimeProvider clock)
    : IHandler<SendInvoiceEmail.Command> {
    public sealed record Command(Guid InvoiceId) : ICommand;

    public async ValueTask<Result> HandleAsync(Command command, CancellationToken ct) {
        var invoice = await db.FindAsync(Invoice.ByKey(command.InvoiceId), ct);
        if (invoice is not { Status: InvoiceStatus.Draft }) return Result.Success(); // already sent, or deleted

        var client = await db.FindAsync(Client.ByKey(invoice.ClientId), ct)
                     ?? throw new InvalidOperationException($"Invoice {invoice.Number} has no client.");
        await email.SendAsync(new InvoiceEmail {
            To = client.Email,
            InvoiceNumber = invoice.Number,
            AmountCents = invoice.AmountCents,
            Currency = invoice.Currency
        }, ct);

        await db.UpdateAsync(
            Invoice.ByKey(invoice.Id),
            [Invoice.Set.Status(InvoiceStatus.Sent), Invoice.Set.SentAt(clock.GetUtcNow())],
            ct);
        return Result.Success();
    }
}
