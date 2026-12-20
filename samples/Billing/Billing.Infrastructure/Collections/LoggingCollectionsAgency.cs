using Billing.Application.Modules.Invoicing.Services;
using Microsoft.Extensions.Logging;

namespace Billing.Infrastructure.Collections;

/// <summary>
/// A stand-in for the collections agency's API behind the Invoicing module's port: it logs what it would send. A real
/// adapter passes the idempotency key on, so the agency ignores a call that a job repeated after a crash.
/// </summary>
public sealed class LoggingCollectionsAgency(ILogger<LoggingCollectionsAgency> logger) : ICollectionsAgency {
    public Task EscalateClientAsync(Guid clientId, int overdueInvoices, string idempotencyKey, CancellationToken ct) {
        logger.LogWarning("Escalating client {ClientId} with {Count} overdue invoices to collections ({Key})",
            clientId, overdueInvoices, idempotencyKey);
        return Task.CompletedTask;
    }

    public Task HandOverInvoiceAsync(CollectionsCase invoice, string idempotencyKey, CancellationToken ct) {
        logger.LogWarning("Handing invoice {Number} over to collections ({Key})", invoice.InvoiceNumber, idempotencyKey);
        return Task.CompletedTask;
    }
}
