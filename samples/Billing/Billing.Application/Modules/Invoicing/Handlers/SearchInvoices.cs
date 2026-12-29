using System.ComponentModel.DataAnnotations;
using Elarion.Abstractions;
using Elarion.Abstractions.Authorization;
using Elarion.Abstractions.Identity;
using Elarion.Abstractions.Paging;
using Elarion.Paging;
using Elarion.Sql;

namespace Billing.Application.Modules.Invoicing.Handlers;

/// <summary>
/// Finds the current account's invoices by a part of their number, for the shell's search field (the module's search
/// provider). A hit shows nothing <see cref="ListInvoices"/> does not, so it requires that permission and has none of its own.
/// </summary>
[Operation("invoices.search")]
[RequirePermission("invoices", Verbs.List)]
[ProducesError(PagingErrorCodes.SortKeyUnknown, ErrorKind.Validation)]
public sealed class SearchInvoices(ISqlSession db, ICurrentUser user)
    : IHandler<SearchInvoices.Query, Result<SearchPage<InvoiceHit>>> {
    private static readonly SqlSortMap<InvoiceHit> Sort = SqlSortMap<InvoiceHit>
        .CreateBuilder("relevance", InvoiceHit.SortBy.Position).ThenBy(InvoiceHit.SortBy.Number).ThenBy(InvoiceHit.SortBy.Id)
        .Build();

    public sealed record Query : IQuery, IOffsetPageRequest {
        /// <summary>What a person typed; every invoice when omitted or blank.</summary>
        [StringLength(100)]
        public string? Search { get; init; }

        /// <inheritdoc />
        public int Page { get; init; } = 1;

        /// <inheritdoc />
        public int Size { get; init; } = 20;

        /// <inheritdoc />
        public string? Sort { get; init; }
    }

    public async ValueTask<Result<SearchPage<InvoiceHit>>> HandleAsync(Query query, CancellationToken ct) {
        if (Sort.Validate(query.Sort) is { } unknownSort) return unknownSort;

        // Without similar words: a number that only resembles the typed one is another invoice.
        return await db.SearchPageAsync(query.Search, $"i.search", s => $"""
            SELECT i.id, i.number, i.status, {s.Position} AS position
            FROM invoices i
            WHERE i.owner_id = {user.UserId} AND {s.Matches}
            """, query, Sort, cancellationToken: ct);
    }
}

/// <summary>A found invoice, and where the typed text stands in its number.</summary>
[SqlRecord]
public sealed partial record InvoiceHit {
    public required Guid Id { get; init; }
    public required string Number { get; init; }
    public required string Status { get; init; }

    /// <summary>What the hits are ordered by: the smaller, the better.</summary>
    public required int Position { get; init; }
}
