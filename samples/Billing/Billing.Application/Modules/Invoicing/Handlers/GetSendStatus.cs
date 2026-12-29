using Billing.Application.Domain;
using Elarion.Abstractions;
using Elarion.Abstractions.Identity;
using Elarion.Abstractions.Mail;
using Elarion.Sql;

namespace Billing.Application.Modules.Invoicing.Handlers;

/// <summary>Reports what became of an invoice's mail, as <see cref="IMailer"/> knows it: <c>Waiting</c> until the mail service
/// took it, and <c>Bounced</c> or <c>Failed</c> when the client did not get it. Requires the <c>invoices.sendStatus</c>
/// permission (ADR-0141).</summary>
[Operation("invoices.sendStatus")]
public sealed class GetSendStatus(ISqlSession db, ICurrentUser user, IMailer mailer)
    : IHandler<GetSendStatus.Query, Result<GetSendStatus.Response, InvoiceNotFound>> {
    public sealed record Query(Guid InvoiceId) : IQuery;

    /// <param name="Mail">The state of the mail, or null for an invoice whose mail is no longer kept.</param>
    /// <param name="SentAt">When the mail service took it.</param>
    public sealed record Response(MailState? Mail, DateTimeOffset? SentAt);

    public async ValueTask<Result<Response, InvoiceNotFound>> HandleAsync(Query query, CancellationToken ct) {
        var invoice = await db.FindAsync(Invoice.ByKey(query.InvoiceId), ct);
        if (invoice is null || invoice.OwnerId != user.UserId) return new InvoiceNotFound(query.InvoiceId);

        var mail = invoice.MailId is { } id ? (await mailer.FindAsync([id], ct)).SingleOrDefault() : null;
        return new Response(mail?.State, mail?.AcceptedAt);
    }
}

/// <summary>The current account has no invoice with the id.</summary>
[DeclaredError("invoices.not_found", ErrorKind.NotFound, Message = "The invoice does not exist.")]
public sealed partial record InvoiceNotFound(Guid InvoiceId);
