namespace Billing.Application.Modules.Invoicing.Services;

/// <summary>
/// The Invoicing module's port to the collections agency, another system: the host supplies the adapter from
/// infrastructure. Only jobs call it, because a call that left the application cannot be rolled back: a job runs it after
/// the decision committed, retries it when the agency is down, and passes its own id as the idempotency key, so the
/// agency recognises a call that a crash made the job repeat.
/// </summary>
public interface ICollectionsAgency {
    /// <summary>Tells the agency that a client has too many overdue invoices and is theirs to follow up.</summary>
    /// <param name="clientId">The client.</param>
    /// <param name="overdueInvoices">How many of the client's invoices are overdue.</param>
    /// <param name="idempotencyKey">The same for every repeat of one escalation.</param>
    /// <param name="ct">Cancels the call.</param>
    Task EscalateClientAsync(Guid clientId, int overdueInvoices, string idempotencyKey, CancellationToken ct);

    /// <summary>Hands one unpaid invoice over to the agency.</summary>
    /// <param name="invoice">The invoice as the agency needs it.</param>
    /// <param name="idempotencyKey">The same for every repeat of one handover.</param>
    /// <param name="ct">Cancels the call.</param>
    Task HandOverInvoiceAsync(CollectionsCase invoice, string idempotencyKey, CancellationToken ct);
}

/// <summary>What the agency gets of an unpaid invoice.</summary>
public sealed record CollectionsCase {
    public required Guid InvoiceId { get; init; }
    public required string InvoiceNumber { get; init; }
    public required string ClientEmail { get; init; }
    public required long AmountCents { get; init; }
    public required string Currency { get; init; }
}
