using Elarion.Sql;

namespace Billing.Application.Modules.Invoicing;

/// <summary>
/// A row of <c>unbilled_time</c>: time booked against a client that no invoice bills yet, written by
/// <see cref="Events.BookedTimeConsumer"/>. Invoicing's own table, in its namespace, since no other module reads it.
/// </summary>
[SqlRecord("unbilled_time")]
public sealed partial record UnbilledTime {
    [SqlKey] public required long EntryId { get; init; }
    public required Guid ClientId { get; init; }
    public required DateOnly Day { get; init; }
    public required int Minutes { get; init; }
}
