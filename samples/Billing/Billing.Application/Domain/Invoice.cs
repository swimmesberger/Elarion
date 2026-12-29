using Elarion.Sql;

namespace Billing.Application.Domain;

/// <summary>A row of <c>invoices</c>: a SQL record in the shared kernel. The status is stored by its name.</summary>
[SqlRecord("invoices")]
public sealed partial record Invoice {
    [SqlKey] public required Guid Id { get; init; }
    public required string OwnerId { get; init; }
    public required Guid ClientId { get; init; }
    public required string Number { get; init; }
    public required long AmountCents { get; init; }
    public required string Currency { get; init; }
    public required InvoiceStatus Status { get; init; }
    public required DateOnly DueDate { get; init; }
    public DateTimeOffset CreatedAt { get; init; }
    public DateTimeOffset? SentAt { get; init; }
    public DateTimeOffset? OverdueNoticeSentAt { get; init; }

    /// <summary>The mail it went out with; the mailer knows what became of it.</summary>
    public Guid? MailId { get; init; }
}

public enum InvoiceStatus {
    Draft,
    Sent,
    Paid,
    Overdue,
    Cancelled,

    /// <summary>Still unpaid after the reminders: handed over to the collections agency.</summary>
    InCollections
}
