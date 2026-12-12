using Billing.Application.Domain;
using Elarion.Abstractions;
using Elarion.Abstractions.Identity;
using Elarion.Sql;

namespace Billing.Application.Modules.Invoicing.Handlers;

/// <summary>
/// The time booked against one of the current account's clients that no invoice bills yet, in minutes: the invoice
/// sheet shows it beside the client picker. Requires <c>invoices.unbilledTime</c>, its own name (ADR-0141).
/// </summary>
[Handler("invoices.unbilledTime")]
public sealed class GetUnbilledTime(ISqlSession db, ICurrentUser user)
    : IHandler<GetUnbilledTime.Query, Result<GetUnbilledTime.Response, InvoiceClientNotFound>> {
    public sealed record Query : IQuery {
        public required Guid ClientId { get; init; }
    }

    /// <param name="Minutes">The unbilled time, in minutes.</param>
    public sealed record Response(int Minutes);

    public async ValueTask<Result<Response, InvoiceClientNotFound>> HandleAsync(Query query, CancellationToken ct) {
        var client = await db.FindAsync(Client.ByKey(query.ClientId), ct);
        if (client is null || client.OwnerId != user.UserId) return new InvoiceClientNotFound(query.ClientId);

        // One value, not rows: a scalar statement. (A declared query answers rows, or the number of rows it changed.)
        var minutes = await db.ExecuteScalarAsync<int>(
            $"SELECT coalesce(sum(minutes), 0)::integer FROM {UnbilledTime.Table} WHERE client_id = {query.ClientId}", ct);
        return new Response(minutes);
    }
}
