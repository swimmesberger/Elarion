using System.ComponentModel.DataAnnotations;
using Elarion.Abstractions;
using Elarion.Abstractions.Authorization;
using Elarion.Abstractions.Identity;
using Elarion.Abstractions.Paging;
using Elarion.Paging;
using Elarion.Sql;

namespace Billing.Application.Modules.Clients.Handlers;

/// <summary>
/// Finds the current account's clients by parts of what a person remembers: number, name and email address, in any order,
/// accents and case ignored. When nothing holds the typed words, it answers the clients that resemble them and says so
/// (<see cref="SearchPage{T}.Similar"/>). Without a search it is the paged list of the clients page. A hit shows nothing
/// <see cref="ListClients"/> does not, so it requires that permission and has none of its own.
/// </summary>
[Operation("clients.search")]
[RequirePermission("clients", Verbs.List)]
[ProducesError(PagingErrorCodes.SortKeyUnknown, ErrorKind.Validation)]
public sealed class SearchClients(ISqlSession db, ICurrentUser user)
    : IHandler<SearchClients.Query, Result<SearchPage<ClientHit>>> {
    // The best hit first; the id breaks ties, so no client appears on two pages.
    private static readonly SqlSortMap<ClientHit> Sort = SqlSortMap<ClientHit>
        .CreateBuilder("relevance", ClientHit.SortBy.Position).ThenBy(ClientHit.SortBy.Name).ThenBy(ClientHit.SortBy.Id)
        .Add("number", ClientHit.SortBy.Number).ThenBy(ClientHit.SortBy.Id)
        .Add("name", ClientHit.SortBy.Name).ThenBy(ClientHit.SortBy.Id)
        .Build();

    public sealed record Query : IQuery, IOffsetPageRequest {
        /// <summary>What a person typed; every client when omitted or blank.</summary>
        [StringLength(100)]
        public string? Search { get; init; }

        /// <inheritdoc />
        public int Page { get; init; } = 1;

        /// <inheritdoc />
        public int Size { get; init; } = 20;

        /// <inheritdoc />
        public string? Sort { get; init; }
    }

    public async ValueTask<Result<SearchPage<ClientHit>>> HandleAsync(Query query, CancellationToken ct) {
        if (Sort.Validate(query.Sort) is { } unknownSort) return unknownSort;

        return await PageAsync(db, user.UserId, query.Search, query, similarWords: true, ct);
    }

    /// <summary>The module's one searched statement; its booking targets (ClientBookingTargets) read it too.</summary>
    internal static Task<SearchPage<ClientHit>> PageAsync(ISqlSession db, string ownerId, string? search,
        IOffsetPageRequest page, bool similarWords, CancellationToken ct) {
        return db.SearchPageAsync(search, $"c.search", s => $"""
            SELECT c.id, c.number, c.name, c.email, {s.Position} AS position
            FROM clients c
            WHERE c.owner_id = {ownerId} AND {s.Matches}
            """, page, Sort, new SqlSearchOptions { SimilarWords = similarWords }, ct);
    }
}

/// <summary>A found client, and where the first typed word stands in it.</summary>
[SqlRecord]
public sealed partial record ClientHit {
    public required Guid Id { get; init; }
    public required string Number { get; init; }
    public required string Name { get; init; }
    public required string Email { get; init; }

    /// <summary>What the hits are ordered by: the smaller, the better.</summary>
    public required int Position { get; init; }
}
