using Billing.Application.Domain;
using Elarion.Abstractions;
using Elarion.Abstractions.Caching;
using Elarion.Abstractions.Identity;
using Elarion.Sql;

namespace Billing.Application.Modules.Invoicing.Handlers;

/// <summary>Lists the current account's invoices through a query cached under its resource, <c>invoices</c>,
/// which <see cref="CreateInvoice"/> invalidates whenever it succeeds. Requires the <c>invoices.list</c>
/// permission (ADR-0141).</summary>
[Operation("invoices.list")]
[Cacheable(DurationSeconds = 30)]
public sealed partial class ListInvoices(ISqlSession db, ICurrentUser user)
    : IHandler<ListInvoices.Query, Result<ListInvoices.Response>> {
    public sealed record Query : IQuery;

    public sealed record Item(
        Guid Id,
        Guid ClientId,
        string Number,
        long AmountCents,
        string Currency,
        string Status,
        DateOnly DueDate);

    public sealed record Response(IReadOnlyList<Item> Invoices);

    public async ValueTask<Result<Response>> HandleAsync(Query query, CancellationToken ct) {
        var invoices = await OfOwnerAsync(db, user.UserId, ct);

        return new Response(invoices.ConvertAll(i => new Item(
            i.Id, i.ClientId, i.Number, i.AmountCents, i.Currency, i.Status.ToString(), i.DueDate)));
    }

    [SqlQuery("""
        SELECT id, owner_id, client_id, number, amount_cents, currency, status, due_date, created_at, sent_at, overdue_notice_sent_at
        FROM invoices WHERE owner_id = @ownerId ORDER BY created_at DESC
        """)]
    private static partial Task<List<Invoice>> OfOwnerAsync(ISqlStatementSession db, string ownerId, CancellationToken ct);
}
