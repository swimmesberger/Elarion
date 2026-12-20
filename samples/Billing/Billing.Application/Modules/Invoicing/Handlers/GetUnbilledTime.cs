using Billing.Application.Domain;
using Elarion.Abstractions;
using Elarion.Abstractions.Identity;
using Elarion.Sql;

namespace Billing.Application.Modules.Invoicing.Handlers;

/// <summary>
/// The time booked against one of the current account's clients that no invoice bills yet, in minutes: the invoice
/// sheet shows it beside the client picker. Requires <c>invoices.unbilledTime</c>, its own name (ADR-0141).
/// </summary>
[Operation("invoices.unbilledTime")]
public sealed partial class GetUnbilledTime(ISqlSession db, ICurrentUser user)
    : IHandler<GetUnbilledTime.Query, Result<GetUnbilledTime.Response, InvoiceClientNotFound>> {
    public sealed record Query : IQuery {
        public required Guid ClientId { get; init; }
    }

    /// <param name="Minutes">The unbilled time, in minutes.</param>
    public sealed record Response(int Minutes);

    public async ValueTask<Result<Response, InvoiceClientNotFound>> HandleAsync(Query query, CancellationToken ct) {
        var client = await db.FindAsync(Client.ByKey(query.ClientId), ct);
        if (client is null || client.OwnerId != user.UserId) return new InvoiceClientNotFound(query.ClientId);

        return new Response(await MinutesOfAsync(db, query.ClientId, ct));
    }

    // The statement returns one row of one column, so the int is that value (spec 0047): the sum, cast to integer so
    // it reads as an int. A client without unbilled time sums to 0, not NULL. Time an invoice billed is not counted.
    [SqlQuery("""
        SELECT coalesce(sum(minutes), 0)::integer FROM booked_time
        WHERE client_id = @clientId AND invoice_id IS NULL
        """)]
    private static partial Task<int> MinutesOfAsync(ISqlStatementSession db, Guid clientId, CancellationToken ct);
}
