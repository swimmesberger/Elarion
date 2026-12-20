using Billing.Application.Domain;
using Billing.Application.Modules.Invoicing.Services;
using Elarion.Abstractions;
using Elarion.Abstractions.Jobs;
using Elarion.Abstractions.Pipeline;
using Elarion.Abstractions.Results;
using Elarion.Sql;

namespace Billing.Application.Modules.Invoicing.Jobs;

/// <summary>
/// Hands an invoice that stayed unpaid through every reminder over to the collections agency, and marks it
/// <see cref="InvoiceStatus.InCollections"/>: the last step of <see cref="Workflows.InvoiceDunning"/>, run as this job.
/// </summary>
[Job("invoicing.handOverInvoice")]
// The agency is another system: the job runs at least once, with the step's id as its id in every attempt, which the
// agency recognises a repeated handover by.
[NoTransaction]
public sealed class HandOverInvoice(IJobContext job, ISqlSession db, ICollectionsAgency agency)
    : IHandler<HandOverInvoice.Command> {
    public sealed record Command(Guid InvoiceId) : ICommand<Command, Unit>;

    public async ValueTask<Result> HandleAsync(Command command, CancellationToken ct) {
        var invoice = await db.FindAsync(Invoice.ByKey(command.InvoiceId), ct);
        if (invoice is not { Status: InvoiceStatus.Overdue }) return Result.Success(); // paid at the last moment, or handed over

        var client = await db.FindAsync(Client.ByKey(invoice.ClientId), ct)
                     ?? throw new InvalidOperationException($"Invoice {invoice.Number} has no client.");
        await agency.HandOverInvoiceAsync(new CollectionsCase {
            InvoiceId = invoice.Id,
            InvoiceNumber = invoice.Number,
            ClientEmail = client.Email,
            AmountCents = invoice.AmountCents,
            Currency = invoice.Currency
        }, job.JobId!.Value.ToString("N"), ct);

        await db.UpdateAsync(Invoice.ByKey(invoice.Id), [Invoice.Set.Status(InvoiceStatus.InCollections)], ct);
        return Result.Success();
    }
}
