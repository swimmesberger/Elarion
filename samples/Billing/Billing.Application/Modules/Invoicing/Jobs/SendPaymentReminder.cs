using Billing.Application.Domain;
using Billing.Application.Modules.Invoicing.Services;
using Elarion.Abstractions;
using Elarion.Abstractions.Jobs;
using Elarion.Abstractions.Pipeline;
using Elarion.Settings;
using Elarion.Sql;

namespace Billing.Application.Modules.Invoicing.Jobs;

/// <summary>
/// Sends one payment reminder of an overdue invoice: a step of <see cref="Workflows.InvoiceDunning"/>, which runs it as
/// this job, with its retries. The command answers nothing: the step answers the handler's <see cref="Result"/>.
/// </summary>
[Job("invoicing.sendPaymentReminder", Retry = InvoiceEmailPolicy.Name)]
// The mail leaves the database, where no rollback reaches it: the job runs at least once. The reminder's row, written
// after the mail went out, makes a second run of the same reminder send nothing.
[NoTransaction]
public sealed class SendPaymentReminder(ISqlSession db, IInvoiceEmailSender email, ISettingsManager settings, TimeProvider clock)
    : IHandler<SendPaymentReminder.Command> {
    /// <param name="InvoiceId">The overdue invoice.</param>
    /// <param name="Reminder">Which reminder: 1 for the first.</param>
    public sealed record Command(Guid InvoiceId, int Reminder) : ICommand;

    public async ValueTask<Result> HandleAsync(Command command, CancellationToken ct) {
        var invoice = await db.FindAsync(Invoice.ByKey(command.InvoiceId), ct);
        if (invoice is not { Status: InvoiceStatus.Overdue }) return Result.Success(); // paid meanwhile, or gone
        if (await db.FindAsync(InvoiceReminder.ByKey(command.InvoiceId, command.Reminder), ct) is not null)
            return Result.Success(); // sent by an earlier run

        var client = await db.FindAsync(Client.ByKey(invoice.ClientId), ct)
                     ?? throw new InvalidOperationException($"Invoice {invoice.Number} has no client.");
        await email.SendReminderAsync(new PaymentReminderEmail {
            To = client.Email,
            InvoiceNumber = invoice.Number,
            AmountCents = invoice.AmountCents,
            Currency = invoice.Currency,
            Reminder = command.Reminder,
            Words = await settings.GetAsync(DunningSettings.Reminder, cancellationToken: ct)
        }, ct);

        await db.InsertAsync(new InvoiceReminder {
            InvoiceId = invoice.Id, Number = command.Reminder, SentAt = clock.GetUtcNow()
        }, ct);
        return Result.Success();
    }
}
