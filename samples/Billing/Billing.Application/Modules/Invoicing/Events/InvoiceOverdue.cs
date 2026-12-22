using Elarion.Abstractions.Messaging;

namespace Billing.Application.Modules.Invoicing.Events;

/// <summary>Announced when a sent invoice passes its due date and is flagged overdue by the nightly
/// <see cref="Jobs.OverdueReminderJob"/>. An <see cref="IIntegrationEvent"/> (after-commit plane): it is
/// recorded in the job's unit of work and delivered once the status change commits, to every module that reacts to the
/// fact (<see cref="OverdueNotice"/>). It carries the invoice and its client, so a consumer needs no read to know
/// whose invoice it is.</summary>
public sealed record InvoiceOverdue(Guid InvoiceId, Guid ClientId) : IIntegrationEvent;
