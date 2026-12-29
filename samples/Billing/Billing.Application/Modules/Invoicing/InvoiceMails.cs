using System.Globalization;
using Billing.Application.Domain;
using Elarion.Abstractions.Mail;

namespace Billing.Application.Modules.Invoicing;

/// <summary>What the mails about an invoice say, and what each is for: <see cref="IMailer"/> sends one mail per purpose.</summary>
internal static class InvoiceMails {
    /// <summary>The invoice itself.</summary>
    public static OutgoingMail Issued(Invoice invoice, string to) {
        return new OutgoingMail {
            To = to,
            Subject = $"Invoice {invoice.Number}",
            Text = $"Hello,\n\nyour invoice {invoice.Number} over {AmountOf(invoice)} is due on {invoice.DueDate:yyyy-MM-dd}.\n"
        };
    }

    /// <summary>A reminder of an overdue invoice: 1 for the first. How it ends is a setting (<see cref="DunningSettings.Reminder"/>).</summary>
    public static OutgoingMail Reminder(Invoice invoice, string to, int number, ReminderMail words) {
        var closing = string.IsNullOrWhiteSpace(words.Closing) ? "" : $"{words.Closing}\n\n";
        return new OutgoingMail {
            To = to,
            ReplyTo = string.IsNullOrWhiteSpace(words.ReplyTo) ? null : words.ReplyTo,
            Subject = $"Reminder {number}: invoice {invoice.Number}",
            Text = $"Hello,\n\nyour invoice {invoice.Number} over {AmountOf(invoice)} was due on {invoice.DueDate:yyyy-MM-dd}. Please pay it.\n\n"
                   + $"{closing}{words.SenderName}\n"
        };
    }

    public static MailSendOptions OnceFor(Invoice invoice) => new() { OnceKey = $"invoice/{invoice.Id}" };

    public static MailSendOptions OnceForReminder(Invoice invoice, int number) => new() { OnceKey = $"invoice/{invoice.Id}/reminder/{number}" };

    private static string AmountOf(Invoice invoice) {
        return string.Create(CultureInfo.InvariantCulture, $"{invoice.AmountCents / 100m:0.00} {invoice.Currency}");
    }
}
