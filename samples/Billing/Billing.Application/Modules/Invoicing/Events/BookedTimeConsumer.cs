using Acme.TimeTracking.Contract;
using Elarion.Abstractions;
using Elarion.Abstractions.Messaging;
using Elarion.Sql;

namespace Billing.Application.Modules.Invoicing.Events;

/// <summary>
/// An event from another module: the TimeTracking packaged module announces each booking with <see cref="TimeBooked"/>,
/// and Invoicing keeps the time booked against a client, unbilled until an invoice bills it, without calling the module. It runs after the
/// booking commits, in a scope of its own. Delivery is at least once, so the entry's id keys the row and a redelivery
/// writes nothing, not even after the time is billed. A target that is no client id was booked by a different application's targets and is ignored.
/// </summary>
[ConsumeEvent]
public sealed class BookedTimeConsumer(ISqlSession db) : IHandler<TimeBooked> {
    public async ValueTask<Result> HandleAsync(TimeBooked booked, CancellationToken ct) {
        if (!Guid.TryParse(booked.TargetId, out var clientId)) return Result.Success();

        await db.ExecuteAsync(
            $"""
             INSERT INTO {BookedTime.Table} (entry_id, client_id, day, minutes)
             VALUES ({booked.EntryId}, {clientId}, {booked.Day}, {booked.Minutes})
             ON CONFLICT (entry_id) DO NOTHING
             """, ct);
        return Result.Success();
    }
}
