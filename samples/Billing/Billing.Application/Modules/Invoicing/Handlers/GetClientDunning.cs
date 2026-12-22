using Billing.Application.Modules.Invoicing.Objects;
using Elarion.Abstractions;
using Elarion.Abstractions.DurableObjects;

namespace Billing.Application.Modules.Invoicing.Handlers;

/// <summary>
/// Where a client stands in dunning, read from the client's durable object through its <c>[ReadsOnly]</c> method: it
/// waits for no running call of the object and opens no transaction, on any node. A client none of whose invoices is
/// overdue has no object and answers zero. Requires the <c>invoices.clientDunning</c> permission (ADR-0141).
/// </summary>
[Operation("invoices.clientDunning")]
public sealed class GetClientDunning(IDurableObjects objects)
    : IHandler<GetClientDunning.Query, Result<GetClientDunning.Response>> {
    public sealed record Query(Guid ClientId) : IQuery;

    public sealed record Response(int OverdueCount, bool Escalated, bool NeedsAttention);

    public async ValueTask<Result<Response>> HandleAsync(Query query, CancellationToken ct) {
        var standing = await objects.Get<IClientDunning>(query.ClientId).StandingAsync(ct);
        if (!standing.IsSuccess) return standing.Error;

        return new Response(standing.Value.OverdueCount, standing.Value.Escalated, standing.Value.NeedsAttention);
    }
}
