using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using Billing.Application.Domain;
using Billing.Application.Modules.Clients.Services;
using Elarion.Abstractions;
using Elarion.Abstractions.Auditing;
using Elarion.Abstractions.Identity;
using Elarion.Sql;

namespace Billing.Application.Modules.Clients.Handlers;

/// <summary>Creates a client. The operation is <c>clients.create</c>, so its resource is <c>clients</c> and,
/// with nothing declared (ADR-0141), the caller needs the <c>clients.create</c> permission, a success invalidates
/// the cache of <c>clients</c>, and the audit record names <c>clients</c>. The DataAnnotations on
/// <see cref="Command"/> auto-attach the framework validation decorator (ADR-0027) ahead of the default pipeline
/// (logging → transaction), so a bad request never opens a transaction. The handler scopes the row to the current
/// user and is exposed as an operation and as an MCP tool. The <c>[Description]</c> attributes flow through to the
/// MCP tool surface. The duplicate email is the declared error <see cref="ClientEmailTaken"/>, a case of the result
/// (ADR-0170), so the generated client types it. The unique index decides it: the insert answers the error, mapped by
/// <c>[SqlUnique]</c> on <see cref="Client"/> (ADR-0173), so two concurrent creates cannot both pass a check made
/// before either inserted.</summary>
[Operation("clients.create")]
[HttpEndpoint("clients")]
[Auditable] // framework audit trail (ADR-0045): one compliance record per invocation, naming the clients resource
[Description("Creates a new client for the current account.")]
public sealed class CreateClient(
    ISqlSession db,
    ICurrentUser user,
    IClientNumberGenerator numbers,
    IAuditScope audit,
    TimeProvider clock
) : IHandler<CreateClient.Command, Result<CreateClient.Response, ClientEmailTaken>> {
    /// <summary>Wire-shape constraints are declarative DataAnnotations (ADR-0027): one source feeds the
    /// auto-attached validation decorator, <c>rpc-schema.json</c>, the OpenAPI document, and the generated
    /// Zod client. Requiredness comes from <c>required</c>/non-nullability — no <c>[Required]</c>.</summary>
    public sealed record Command : ICommand {
        [Description("The client's display name.")]
        [StringLength(200, MinimumLength = 1)]
        public required string Name { get; init; }

        [Description("The client's billing email address.")]
        [EmailAddress]
        [StringLength(320)]
        public required string Email { get; init; }
    }

    public sealed record Response(Guid Id, string Number);

    public async ValueTask<Result<Response, ClientEmailTaken>> HandleAsync(Command command, CancellationToken ct) {
        var inserted = await db.InsertAsync(new Client {
            Id = Guid.CreateVersion7(),
            OwnerId = user.UserId,
            Number = await numbers.NextAsync(user.UserId, ct),
            Name = command.Name,
            Email = command.Email,
            CreatedAt = clock.GetUtcNow()
        }, ct);

        return inserted switch {
            Client client => Created(client),
            ClientEmailTaken taken => taken, // ux_clients_owner_email; the savepoint keeps the transaction going
            AppError error => error
        };

        Response Created(Client client) {
            // The framework audit trail captured this whole invocation automatically ([Auditable] above), under the
            // operation's resource, clients; SetResourceId pins WHICH client, so the compliance record is queryable
            // by resource. The record commits atomically with the transaction.
            audit.SetResourceId(client.Id.ToString());
            return new Response(client.Id, client.Number);
        }
    }
}
