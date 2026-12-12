using Elarion.Sql;

namespace Billing.Application.Modules.Invoicing;

/// <summary>
/// A row of <c>booked_time</c>: time booked against a client, written by <see cref="Events.BookedTimeConsumer"/>, and
/// the invoice that billed it, none until an invoice does. Invoicing's own table, in its namespace, since no other
/// module reads it.
/// </summary>
[SqlRecord("booked_time")]
public sealed partial record BookedTime {
    [SqlKey] public required long EntryId { get; init; }
    public required Guid ClientId { get; init; }
    public required DateOnly Day { get; init; }
    public required int Minutes { get; init; }

    /// <summary>The invoice that billed the time; null while it is unbilled.</summary>
    public Guid? InvoiceId { get; init; }

    /// <summary>
    /// Bills the client's unbilled time with <paramref name="invoiceId"/> and answers how many entries it billed: the
    /// statement changes rows and returns none, so the int is the rows it changed (spec 0047). It runs in the creating
    /// command's unit of work, so the time is billed with the invoice, or not at all.
    /// </summary>
    [SqlQuery("UPDATE booked_time SET invoice_id = @invoiceId WHERE client_id = @clientId AND invoice_id IS NULL")]
    internal static partial Task<int> BillAsync(ISqlStatementSession db, Guid invoiceId, Guid clientId, CancellationToken ct);
}
