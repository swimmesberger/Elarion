using Billing.Application.Domain;
using Elarion.Abstractions;
using Elarion.Abstractions.Identity;
using Elarion.Sql;

namespace Billing.Application.Modules.Clients.Handlers;

/// <summary>
/// Moves a client to another tier. The tier decides the queue of each receipt scan when the receipt is uploaded, so the
/// change holds for the receipts uploaded from now on: a scan that already waits stays in the queue it was enqueued in,
/// and a client who turns premium does not overtake the free clients with the receipts handed in before. Requires the
/// <c>clients.setTier</c> permission (ADR-0141).
/// </summary>
[Operation("clients.setTier")]
public sealed class SetClientTier(ISqlSession db, ICurrentUser user)
    : IHandler<SetClientTier.Command, Result<SetClientTier.Response, ClientNotFound>> {
    public sealed record Command(Guid ClientId, ClientTier Tier) : ICommand;

    public sealed record Response(Guid ClientId, ClientTier Tier);

    public async ValueTask<Result<Response, ClientNotFound>> HandleAsync(Command command, CancellationToken ct) {
        var client = await db.FindAsync(Client.ByKey(command.ClientId), ct);
        if (client is null || client.OwnerId != user.UserId) return new ClientNotFound(command.ClientId);

        await db.UpdateAsync(Client.ByKey(client.Id), [Client.Set.Tier(command.Tier)], ct);
        return new Response(client.Id, command.Tier);
    }
}
