using Billing.Application.Domain;
using Billing.Application.Modules.Core.Contracts;
using Elarion.Abstractions;
using Elarion.Abstractions.Results;
using Elarion.Sql;

namespace Billing.Application.Modules.Core.Services;

/// <summary>Core-internal implementation of the <see cref="IAccountStanding"/> contract. It sums the
/// customer's <em>outstanding</em> invoices (sent or overdue, not yet paid) in one statement on the SQL session and
/// rejects a new invoice that would push the total past a credit limit.
/// Registered against the contract via <c>[Service(typeof(IAccountStanding))]</c> and kept <c>internal</c>,
/// so other modules depend on the published contract, never this class. The limit is a constant here for the
/// sample; a real app would source it per customer.</summary>
[Service(typeof(IAccountStanding))]
internal sealed class AccountStanding(ISqlSession db) : IAccountStanding {
    private const long CreditLimitCents = 1_000_000; // €10,000 per customer, for the sample

    public async ValueTask<Result<Unit, CreditLimitExceeded>> EnsureCanInvoiceAsync(Guid clientId, long amountCents,
        CancellationToken ct = default) {
        var outstanding = await db.ExecuteScalarAsync<long>(
            $"""
             SELECT coalesce(sum(amount_cents), 0)::bigint FROM {Invoice.Table}
             WHERE client_id = {clientId} AND status IN ({InvoiceStatus.Sent}, {InvoiceStatus.Overdue})
             """, ct);

        if (outstanding + amountCents > CreditLimitCents)
            return new CreditLimitExceeded(outstanding, amountCents, CreditLimitCents);

        return Unit.Value;
    }
}
