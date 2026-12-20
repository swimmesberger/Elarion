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
[Operation("clients.list")]
[Cacheable(DurationSeconds = 60)]
public sealed partial class ListClients(ISqlSession db, ICurrentUser user)
    : IHandler<ListClients.Query, Result<ListClients.Response>> {
    /// <param name="Search">The start of a client's name or number; every client when omitted or blank.</param>
    public sealed record Query(string? Search = null) : IQuery;

    public sealed record Item(Guid Id, string Number, string Name, string Email);

    public sealed record Response(IReadOnlyList<Item> Clients);

    public async ValueTask<Result<Response>> HandleAsync(Query query, CancellationToken ct) {
        var prefix = string.IsNullOrWhiteSpace(query.Search) ? null : Prefix(query.Search);
        var clients = await OfOwnerAsync(db, user.UserId, prefix, ct);

        return new Response(clients.ConvertAll(c => new Item(c.Id, c.Number, c.Name, c.Email)));
    }

    // A declared query (ADR-0194): the text is fixed when the project builds and checked against the schema snapshot.
    // The search is an optional filter, so the generator writes one text without it and one with it (spec 0044). The
    // module's booking targets (ClientBookingTargets) search with it too, so it is the module's, not this handler's.
    [SqlQuery("""
        SELECT id, owner_id, number, name, email, created_at, tier FROM clients
        WHERE owner_id = @ownerId
          AND (@prefix IS NULL OR (lower(name) LIKE @prefix ESCAPE '\' OR lower(number) LIKE @prefix ESCAPE '\'))
        ORDER BY number
        """)]
    internal static partial Task<List<Client>> OfOwnerAsync(
        ISqlStatementSession db, string ownerId, string? prefix, CancellationToken ct);

    // A LIKE pattern for "starts with": the text's own wildcards and the escape character match themselves.
    internal static string Prefix(string search) =>
        search.Trim().ToLowerInvariant().Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_") + "%";
}
