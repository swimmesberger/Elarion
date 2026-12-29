using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using Billing.Application.Domain;
using Billing.Application.Modules.Core.Contracts;
using Billing.Application.Modules.Invoicing.Events;
using Elarion.Abstractions;
using Elarion.Abstractions.Auditing;
using Elarion.Abstractions.Identity;
using Elarion.Abstractions.Mail;
using Elarion.Abstractions.Messaging;
using Elarion.Abstractions.Pipeline;
using Elarion.Abstractions.Results;
using Elarion.Sql;

namespace Billing.Application.Modules.Invoicing.Handlers;

/// <summary>Issues an invoice and mails it to the client; the caller follows the mail through
/// <see cref="GetSendStatus"/> with the invoice id. Requires the <c>invoices.create</c> permission and invalidates the
/// cache of <c>invoices</c>, both by default (ADR-0141).
/// The <see cref="InvoiceCreated"/> integration event and the mail are written in the same unit of work: they commit with
/// the invoice, or not at all. The result names its declared errors (ADR-0170): the
/// unknown client, and the credit-limit refusal that Core's account-standing contract returns.
/// The invoice number is the count of the owner's invoices plus one: a read, then a write. <c>[Exclusive]</c> runs
/// invoice creations one after another (ADR-0156), so two at once cannot read the same count and the second never
/// fails on the unique number; a creation that waits longer than the lock timeout answers <c>concurrency.locked</c>.
/// The owner is not a member of the request, so the scope is one constant key.</summary>
[Operation("invoices.create")]
[Exclusive("invoices.numbering")]
[Auditable] // framework audit trail (ADR-0045): one compliance record per invocation, naming the invoices resource
[Description("Creates an invoice and mails it to the client in the background.")]
public sealed class CreateInvoice(
    ISqlSession db,
    ICurrentUser user,
    IMailer mailer,
    IIntegrationEventBus integrationEvents,
    IAccountStanding accountStanding,
    IAuditScope audit,
    TimeProvider clock
) : IHandler<CreateInvoice.Command, Result<CreateInvoice.Response, InvoiceClientNotFound, CreditLimitExceeded>> {
    /// <summary>Tier-1 wire-shape constraints live here as DataAnnotations (ADR-0027); the "due date must be
    /// set" rule is not a static shape constraint, so it is a tier-2 check inside the handler.</summary>
    public sealed record Command : ICommand {
        public required Guid ClientId { get; init; }

        [Description("Invoice total in minor units, e.g. 1999 = €19.99.")]
        [Range(1, double.MaxValue)]
        public required long AmountCents { get; init; }

        [Length(3, 3)] public required string Currency { get; init; }
        public required DateOnly DueDate { get; init; }
    }

    public sealed record Response(Guid InvoiceId, string Number);

    public async ValueTask<Result<Response, InvoiceClientNotFound, CreditLimitExceeded>> HandleAsync(
        Command command, CancellationToken ct) {
        // Tier-2 rule (ADR-0027): "the due date must be set" is not expressible as a static shape constraint
        // (a missing DateOnly deserializes to its default), so it lives in the handler, surfaced through the
        // same field-keyed validation channel the auto-attached decorator uses.
        if (command.DueDate == default)
            return AppError.Validation(
                "A due date is required.",
                new Dictionary<string, string[]> { ["dueDate"] = ["A due date is required."] });

        var client = await db.FindAsync(Client.ByKey(command.ClientId), ct);
        if (client is null || client.OwnerId != user.UserId) return new InvoiceClientNotFound(command.ClientId);

        // Cross-module domain call (ADR-0002): ask the Core module's published account-standing policy whether
        // this customer may be invoiced, through its [ModuleContract] — not by reaching into Core's internals
        // or reimplementing the credit rule here. The switch names every case of the policy's result: when the policy
        // declares a further error, this handler stops building until it decides what to do with it (ELRPC032).
        switch (await accountStanding.EnsureCanInvoiceAsync(command.ClientId, command.AmountCents, ct)) {
            case CreditLimitExceeded refused: return refused;
            case AppError error: return error;
            case Unit: break;
        }

        var count = await db.QueryValueAsync<long>(
            $"SELECT count(*) FROM {Invoice.Table} WHERE owner_id = {user.UserId}", ct);
        var now = clock.GetUtcNow();
        var invoice = new Invoice {
            Id = Guid.CreateVersion7(),
            OwnerId = user.UserId,
            ClientId = command.ClientId,
            Number = $"INV-{count + 1:D6}",
            AmountCents = command.AmountCents,
            Currency = command.Currency,
            Status = InvoiceStatus.Sent,
            DueDate = command.DueDate,
            CreatedAt = now,
            SentAt = now
        };

        // The mail, the event and the invoice are written in the same unit of work: they commit together, or not at all. The
        // mailer sends the mail, tries again while the mail service is away, and knows what became of it.
        var mail = await mailer.EnqueueAsync(InvoiceMails.Issued(invoice, client.Email), InvoiceMails.OnceFor(invoice), ct);
        if (!mail.IsSuccess) return mail.Error;
        await db.InsertAsync(invoice with { MailId = mail.Value.Id }, ct);
        await integrationEvents.PublishAsync(new InvoiceCreated(invoice.Id), ct);

        // The client's unbilled time is billed by this invoice, in the same unit of work: a second invoice does not bill
        // it again, and a failed one bills nothing.
        await db.RunAsync(BookedTime.Bill(invoice.Id, command.ClientId), ct);

        // The record already names the operation's resource, invoices; this pins which invoice.
        audit.SetResourceId(invoice.Id.ToString());
        return new Response(invoice.Id, invoice.Number);
    }
}

/// <summary>No client of the current account has the id the invoice names.</summary>
[DeclaredError("invoices.client_not_found", ErrorKind.NotFound, Message = "The invoice names a client that does not exist.")]
public sealed partial record InvoiceClientNotFound(Guid ClientId);
