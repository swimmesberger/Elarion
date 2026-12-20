using Elarion.Sql;

namespace Billing.Application.Modules.Invoicing;

/// <summary>
/// A row of <c>invoice_reminders</c>: a payment reminder that went out for an overdue invoice. Written by
/// <see cref="Jobs.SendPaymentReminder"/> after the mail, so a second run of the same reminder finds it and sends nothing.
/// </summary>
[SqlRecord("invoice_reminders")]
public sealed partial record InvoiceReminder {
    [SqlKey] public required Guid InvoiceId { get; init; }
    [SqlKey] public required int Number { get; init; }
    public required DateTimeOffset SentAt { get; init; }
}
