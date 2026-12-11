using Billing.Application.Domain;
using Elarion.Abstractions;
using Elarion.Abstractions.Caching;
using Elarion.Abstractions.Identity;
using Elarion.Sql;

namespace Billing.Application.Modules.Clients.Handlers;

/// <summary>Lists the current account's clients. Requires the <c>clients.list</c> permission, its own name, and is
/// cached under its resource, <c>clients</c>, which <see cref="CreateClient"/> invalidates by default, so the list
/// refreshes the moment a client is added (ADR-0141).</summary>
[Handler("clients.list")]
[Cacheable(DurationSeconds = 60)]
public sealed class ListClients(ISqlSession db, ICurrentUser user)
    : IHandler<ListClients.Query, Result<ListClients.Response>> {
    public sealed record Query : IQuery;

    public sealed record Item(Guid Id, string Number, string Name, string Email);

    public sealed record Response(IReadOnlyList<Item> Clients);

    public async ValueTask<Result<Response>> HandleAsync(Query query, CancellationToken ct) {
        var clients = await db.QueryAsync<Client>(
            $"{Client.Select} WHERE owner_id = {user.UserId} ORDER BY number", ct);

        return new Response(clients.ConvertAll(c => new Item(c.Id, c.Number, c.Name, c.Email)));
    }
}
