using Acme.TimeTracking.Contract;
using Billing.Application.Domain;
using Billing.Application.Modules.Clients.Handlers;
using Elarion.Abstractions;
using Elarion.Abstractions.Identity;
using Elarion.Sql;

namespace Billing.Application.Modules.Clients.Services;

/// <summary>
/// The application's side of the TimeTracking packaged module: its required port <see cref="IBookingTargets"/>, which
/// says what time can be booked against. Here that is the current account's clients, by id; the module keeps the id as
/// text and knows nothing else of a client. Registered against the port with <c>[Service]</c> and kept internal, like
/// any implementation of a contract. The host refuses to start without exactly one implementation (ADR-0153), so
/// switching Clients off while TimeTracking is on refuses too.
/// </summary>
[Service(typeof(IBookingTargets))]
internal sealed class ClientBookingTargets(ISqlSession db, ICurrentUser user) : IBookingTargets {
    public async ValueTask<IReadOnlyList<BookingTarget>> SearchAsync(string? text, int limit,
        CancellationToken cancellationToken) {
        // The clients list's own search: the name or number starts with the text, ignoring case.
        var prefix = text is null ? null : ListClients.Prefix(text);
        var clients = await db.RunAsync(ListClients.OfOwner(user.UserId, prefix), cancellationToken);
        return [.. clients.Take(limit).Select(Target)];
    }

    public async ValueTask<BookingTarget?> FindAsync(string id, CancellationToken cancellationToken) {
        if (!Guid.TryParse(id, out var clientId)) return null;

        var client = await db.FindAsync(Client.ByKey(clientId), cancellationToken);
        return client is null || client.OwnerId != user.UserId ? null : Target(client);
    }

    private static BookingTarget Target(Client client) => new(client.Id.ToString(), client.Name);
}
