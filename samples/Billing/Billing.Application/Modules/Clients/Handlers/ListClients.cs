using Billing.Application.Domain;
using Elarion.Abstractions;
using Elarion.Abstractions.Caching;
using Elarion.Abstractions.Identity;
using Elarion.Sql;

namespace Billing.Application.Modules.Clients.Handlers;

/// <summary>Lists the current account's clients. Requires the <c>clients.list</c> permission, its own name, and is
/// cached under its resource, <c>clients</c>, which <see cref="CreateClient"/> invalidates by default, so the list
/// refreshes the moment a client is added (ADR-0141). <see cref="Query.Search"/> narrows the list to the clients whose
/// name or number starts with it, ignoring case: the invoice form's client picker searches with it as the person types.</summary>
[Handler("clients.list")]
[Cacheable(DurationSeconds = 60)]
public sealed class ListClients(ISqlSession db, ICurrentUser user)
    : IHandler<ListClients.Query, Result<ListClients.Response>> {
    /// <param name="Search">The start of a client's name or number; every client when omitted or blank.</param>
    public sealed record Query(string? Search = null) : IQuery;

    public sealed record Item(Guid Id, string Number, string Name, string Email);

    public sealed record Response(IReadOnlyList<Item> Clients);

    public async ValueTask<Result<Response>> HandleAsync(Query query, CancellationToken ct) {
        var clients = string.IsNullOrWhiteSpace(query.Search)
            ? await db.QueryAsync<Client>($"{Client.Select} WHERE owner_id = {user.UserId} ORDER BY number", ct)
            : await db.QueryAsync<Client>(
                $"""
                 {Client.Select} WHERE owner_id = {user.UserId}
                   AND (lower(name) LIKE {Prefix(query.Search)} ESCAPE '\' OR lower(number) LIKE {Prefix(query.Search)} ESCAPE '\')
                 ORDER BY number
                 """, ct);

        return new Response(clients.ConvertAll(c => new Item(c.Id, c.Number, c.Name, c.Email)));
    }

    // A LIKE pattern for "starts with": the text's own wildcards and the escape character match themselves.
    private static string Prefix(string search) =>
        search.Trim().ToLowerInvariant().Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_") + "%";
}
