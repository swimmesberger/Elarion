using Billing.Application.Domain;
using Elarion.Abstractions;
using Elarion.Abstractions.Caching;
using Elarion.Abstractions.Identity;
using Elarion.Sql;

namespace Billing.Application.Modules.Clients.Handlers;

/// <summary>Lists the current account's clients. Requires the <c>clients.list</c> permission, its own name, and is
/// cached under its resource, <c>clients</c>, which <see cref="CreateClient"/> invalidates by default, so the list
/// refreshes the moment a client is added (ADR-0141). It is not paged: the links to a client read its name from it.
/// <see cref="SearchClients"/> finds clients and pages them.</summary>
[Operation("clients.list")]
[Cacheable(DurationSeconds = 60)]
public sealed partial class ListClients(ISqlSession db, ICurrentUser user)
    : IHandler<ListClients.Query, Result<ListClients.Response>> {
    public sealed record Query : IQuery;

    public sealed record Item(Guid Id, string Number, string Name, string Email);

    public sealed record Response(IReadOnlyList<Item> Clients);

    public async ValueTask<Result<Response>> HandleAsync(Query query, CancellationToken ct) {
        var clients = await db.RunAsync(OfOwner(user.UserId), ct);

        return new Response(clients.ConvertAll(c => new Item(c.Id, c.Number, c.Name, c.Email)));
    }

    // A declared query (ADR-0194): the text is fixed when the project builds and checked against the schema snapshot.
    [SqlQuery("""
        SELECT id, owner_id, number, name, email, created_at, tier FROM clients
        WHERE owner_id = @ownerId
        ORDER BY number
        """)]
    private static partial SqlQuery<List<Client>> OfOwner(string ownerId);
}
