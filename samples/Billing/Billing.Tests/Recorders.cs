using System.Collections.Concurrent;
using Billing.Application.Modules.Invoicing.Services;

namespace Billing.Tests;

/// <summary>An email sender that keeps what it was asked to send.</summary>
public sealed class RecordingMail : IInvoiceEmailSender {
    public ConcurrentQueue<InvoiceEmail> Invoices { get; } = new();

    public ConcurrentQueue<PaymentReminderEmail> Reminders { get; } = new();

    public Task SendAsync(InvoiceEmail email, CancellationToken ct) {
        Invoices.Enqueue(email);
        return Task.CompletedTask;
    }

    public Task SendReminderAsync(PaymentReminderEmail email, CancellationToken ct) {
        Reminders.Enqueue(email);
        return Task.CompletedTask;
    }
}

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
