using Billing.Application.Domain;
using Elarion.Abstractions;
using Elarion.Abstractions.Jobs;
using Elarion.Abstractions.Mail;
using Elarion.Settings;
using Elarion.Sql;

namespace Billing.Application.Modules.Invoicing.Jobs;

/// <summary>
/// Sends one payment reminder of an overdue invoice: a step of <see cref="Workflows.InvoiceDunning"/>, which runs it as
/// this job. The mail commits with the end of the step, and its once-key makes a second run of the same reminder send nothing.
/// </summary>
[Job("invoicing.sendPaymentReminder")]
public sealed class SendPaymentReminder(ISqlSession db, IMailer mailer, ISettingsManager settings) : IHandler<SendPaymentReminder.Command> {
    /// <param name="InvoiceId">The overdue invoice.</param>
    /// <param name="Reminder">Which reminder: 1 for the first.</param>
    public sealed record Command(Guid InvoiceId, int Reminder) : ICommand;

    public async ValueTask<Result> HandleAsync(Command command, CancellationToken ct) {
        var invoice = await db.FindAsync(Invoice.ByKey(command.InvoiceId), ct);
        if (invoice is not { Status: InvoiceStatus.Overdue }) return Result.Success(); // paid meanwhile, or gone

        var client = await db.FindAsync(Client.ByKey(invoice.ClientId), ct)
                     ?? throw new InvalidOperationException($"Invoice {invoice.Number} has no client.");
        var words = await settings.GetAsync(DunningSettings.Reminder, cancellationToken: ct);
        var mail = await mailer.EnqueueAsync(InvoiceMails.Reminder(invoice, client.Email, command.Reminder, words),
            InvoiceMails.OnceForReminder(invoice, command.Reminder), ct);
        return mail.IsSuccess ? Result.Success() : mail.Error;
    }
}
