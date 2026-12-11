using Billing.Application.Domain;
using Elarion.Abstractions;
using Elarion.Abstractions.Caching;
using Elarion.Abstractions.Identity;
using Elarion.Sql;

namespace Billing.Application.Modules.Invoicing.Handlers;

/// <summary>Lists the current account's invoices through a query cached under its resource, <c>invoices</c>,
/// which <see cref="CreateInvoice"/> invalidates whenever it succeeds. Requires the <c>invoices.list</c>
/// permission (ADR-0141).</summary>
[Handler("invoices.list")]
[Cacheable(DurationSeconds = 30)]
public sealed class ListInvoices(ISqlSession db, ICurrentUser user)
    : IHandler<ListInvoices.Query, Result<ListInvoices.Response>> {
    public sealed record Query : IQuery;

    public sealed record Item(
        Guid Id,
        string Number,
        long AmountCents,
        string Currency,
        string Status,
        DateOnly DueDate);

    public sealed record Response(IReadOnlyList<Item> Invoices);

    public async ValueTask<Result<Response>> HandleAsync(Query query, CancellationToken ct) {
        var invoices = await db.QueryAsync<Invoice>(
            $"{Invoice.Select} WHERE owner_id = {user.UserId} ORDER BY created_at DESC", ct);

        return new Response(invoices.ConvertAll(i => new Item(
            i.Id, i.Number, i.AmountCents, i.Currency, i.Status.ToString(), i.DueDate)));
    }
}
