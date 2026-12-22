using Billing.Application.Domain;
using Elarion.Abstractions;
using Elarion.Abstractions.Caching;
using Elarion.Abstractions.Identity;
using Elarion.Sql;

namespace Billing.Application.Modules.Clients.Handlers;

/// <summary>Reads a client by id. The call is gated before it runs without a declaration (ADR-0141): the generated
/// authorization decorator denies a caller without the <c>clients.get</c> permission with a 403 — the same check
/// under JSON-RPC, MCP, and HTTP. An <see cref="IQuery"/>, so the pipeline's transaction stage does not wrap it
/// (ADR-0146); <c>[Cacheable]</c> caches per-user (the default scope) under its resource,
/// <c>clients</c>, and the query is scoped to <c>OwnerId == user.UserId</c> so one account never sees another's
/// data. An unknown id answers the declared error <see cref="ClientNotFound"/>, a case of the result (ADR-0170).</summary>
[Operation("clients.get")]
[HttpEndpoint("clients/{id}")]
[Cacheable(DurationSeconds = 120)]
public sealed class GetClient(ISqlSession db, ICurrentUser user)
    : IHandler<GetClient.Query, Result<GetClient.Response, ClientNotFound>> {
    public sealed record Query(Guid Id) : IQuery;

    public sealed record Response(Guid Id, string Number, string Name, string Email);

    public async ValueTask<Result<Response, ClientNotFound>> HandleAsync(Query query, CancellationToken ct) {
        // By key, with no SQL; a client of another account is as missing as one that does not exist.
        var client = await db.FindAsync(Client.ByKey(query.Id), ct);

        return client is null || client.OwnerId != user.UserId
            ? new ClientNotFound(query.Id)
            : new Response(client.Id, client.Number, client.Name, client.Email);
    }
}
