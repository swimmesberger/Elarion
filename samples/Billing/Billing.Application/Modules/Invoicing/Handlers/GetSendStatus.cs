using Billing.Application.Domain;
using Elarion.Abstractions;
using Elarion.Abstractions.Identity;
using Elarion.Sql;

namespace Billing.Application.Modules.Invoicing.Handlers;

/// <summary>Reports whether an invoice's email went out, from the invoice itself: <c>Draft</c> while the send job
/// is still queued or retrying, <c>Sent</c> (with the time) once it delivered. The invoice row is durable, so the answer
/// survives a restart, which the scheduler's in-memory job state would not. Requires the <c>invoices.sendStatus</c>
/// permission (ADR-0141).</summary>
[Handler("invoices.sendStatus")]
public sealed class GetSendStatus(ISqlSession db, ICurrentUser user)
    : IHandler<GetSendStatus.Query, Result<GetSendStatus.Response, InvoiceNotFound>> {
    public sealed record Query(Guid InvoiceId) : IQuery;

    public sealed record Response(string Status, DateTimeOffset? SentAt);

    public async ValueTask<Result<Response, InvoiceNotFound>> HandleAsync(Query query, CancellationToken ct) {
        var invoice = await db.FindAsync(Invoice.ByKey(query.InvoiceId), ct);
        if (invoice is null || invoice.OwnerId != user.UserId) return new InvoiceNotFound(query.InvoiceId);

        return new Response(invoice.Status.ToString(), invoice.SentAt);
    }
}

/// <summary>The current account has no invoice with the id.</summary>
[DeclaredError("invoices.not_found", ErrorKind.NotFound, Message = "The invoice does not exist.")]
public sealed partial record InvoiceNotFound(Guid InvoiceId);
