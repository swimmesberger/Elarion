namespace Billing.Application.Modules.Invoicing.Services;

/// <summary>The Invoicing module's email port. The concrete sender is a platform capability the host
/// supplies from infrastructure, keeping the flaky external dependency behind an interface the
/// resilience policy can wrap.</summary>
public interface IInvoiceEmailSender {
    Task SendAsync(InvoiceEmail email, CancellationToken ct);

    /// <summary>Reminds a client of an overdue invoice.</summary>
    Task SendReminderAsync(PaymentReminderEmail email, CancellationToken ct);
}

public sealed record InvoiceEmail {
    public required string To { get; init; }
    public required string InvoiceNumber { get; init; }
    public required long AmountCents { get; init; }
    public required string Currency { get; init; }
}

/// <summary>A reminder of an overdue invoice: the first, the second, and so on.</summary>
public sealed record PaymentReminderEmail {
    public required string To { get; init; }
    public required string InvoiceNumber { get; init; }
    public required long AmountCents { get; init; }
    public required string Currency { get; init; }
    public required int Reminder { get; init; }

    /// <summary>Who sends it and how it ends, as the setting <c>dunning:reminder</c> says when the mail goes out.</summary>
    public required ReminderMail Words { get; init; }
}
