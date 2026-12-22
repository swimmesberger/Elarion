using Billing.Application.Modules.Clients;
using Elarion.Sql;

namespace Billing.Application.Domain;

/// <summary>
/// A row of <c>clients</c>: a SQL record in the shared kernel, under no <c>[AppModule]</c>, because more than one module
/// reads it. The SQL generator writes its mapper and its key statements at build time. The unique index
/// <c>ux_clients_owner_email</c> is mapped to the declared error <see cref="ClientEmailTaken"/>, so an insert that
/// violates it answers that error as a case of its result (ADR-0173).
/// </summary>
[SqlRecord("clients")]
[SqlUnique("ux_clients_owner_email", typeof(ClientEmailTaken))]
public sealed partial record Client {
    [SqlKey] public required Guid Id { get; init; }
    public required string OwnerId { get; init; }
    public required string Number { get; init; }
    public required string Name { get; init; }
    public required string Email { get; init; }
    public DateTimeOffset CreatedAt { get; init; }

    /// <summary>What the client pays for. It decides, among other things, which queue the client's receipts are read in.</summary>
    public ClientTier Tier { get; init; }
}

/// <summary>A client's tier, stored by its name; a new client is <see cref="Free"/>.</summary>
public enum ClientTier {
    Free,
    Premium
}
