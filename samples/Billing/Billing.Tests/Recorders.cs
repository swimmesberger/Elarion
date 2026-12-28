using System.Collections.Concurrent;
using Billing.Application.Modules.Invoicing.Services;

namespace Billing.Tests;

/// <summary>A collections agency that keeps what it was told.</summary>
public sealed class RecordingCollectionsAgency : ICollectionsAgency {
    public ConcurrentQueue<(Guid ClientId, int OverdueInvoices)> Escalations { get; } = new();

    public ConcurrentQueue<CollectionsCase> HandOvers { get; } = new();

    public Task EscalateClientAsync(Guid clientId, int overdueInvoices, string idempotencyKey, CancellationToken ct) {
        Escalations.Enqueue((clientId, overdueInvoices));
        return Task.CompletedTask;
    }

    public Task HandOverInvoiceAsync(CollectionsCase invoice, string idempotencyKey, CancellationToken ct) {
        HandOvers.Enqueue(invoice);
        return Task.CompletedTask;
    }
}
