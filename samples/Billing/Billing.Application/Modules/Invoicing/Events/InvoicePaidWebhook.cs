using Elarion.Abstractions.Authorization;
using Elarion.Abstractions.Webhooks;

namespace Billing.Application.Modules.Invoicing.Events;

/// <summary>What another company's server learns when an invoice is paid: a contract with people nobody here can ask to change, so it has
/// only what they need. Whoever lets an endpoint get it has to be allowed to list the invoices.</summary>
[WebhookEvent("invoice.paid", Description = "A client paid an invoice in full.")]
[RequirePermission("invoices", "list")]
public sealed record InvoicePaidWebhook : IWebhookEvent {
    public required Guid InvoiceId { get; init; }
    public required string Number { get; init; }
    public required long AmountCents { get; init; }
    public required string Currency { get; init; }
    public required DateTimeOffset PaidAt { get; init; }
}
