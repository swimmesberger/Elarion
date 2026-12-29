using Elarion.Abstractions.Authorization;
using Elarion.Abstractions.Paging;
using Elarion.Sql;

namespace Elarion.Tests.SqlMapping.Search;

/// <summary>The searched record of spec 0166. It does not map the search column, which only the database writes.</summary>
[SqlRecord("searched_clients")]
public sealed partial record SearchedClient {
    [SqlKey] public required Guid Id { get; init; }

    public required Guid OwnerId { get; init; }

    public required string Number { get; init; }

    public required string Name { get; init; }

    public string Email { get; init; } = "";
}

/// <summary>Who may see a client: its owner and whoever it is shared with.</summary>
[ResourceFilter<SearchedClient>(OwnerProperty = nameof(SearchedClient.OwnerId), Shared = true)]
public sealed partial class SearchedClientAccess;

/// <summary>A hit: what the list shows, and where the first typed word stands.</summary>
[SqlRecord]
public sealed partial record SearchedClientHit {
    public required Guid Id { get; init; }

    public required string Number { get; init; }

    public required string Name { get; init; }

    public required int Position { get; init; }
}

/// <summary>A record with a tenant, whose statement names the tenant itself.</summary>
[SqlRecord("searched_tickets")]
[SqlTenantScoped]
public sealed partial record SearchedTicket {
    [SqlKey] public required Guid Id { get; init; }

    public Guid TenantId { get; init; }

    public required Guid OwnerId { get; init; }

    public required string Title { get; init; }
}

/// <summary>Who may see a ticket, which says nothing about its tenant.</summary>
[ResourceFilter<SearchedTicket>(OwnerProperty = nameof(SearchedTicket.OwnerId), Shared = true)]
public sealed partial class SearchedTicketAccess;

/// <summary>A hit among the tickets.</summary>
[SqlRecord]
public sealed partial record SearchedTicketHit {
    public required Guid Id { get; init; }

    public required int Position { get; init; }
}

/// <summary>The page a test asks for.</summary>
public sealed record SearchRequest(int Page = 1, int Size = 25, string? Sort = null) : IOffsetPageRequest;
