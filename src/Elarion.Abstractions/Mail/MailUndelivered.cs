using Elarion.Abstractions.Messaging;

namespace Elarion.Abstractions.Mail;

/// <summary>
/// A mail did not arrive, or nobody knows whether it did: published once per mail, in the transaction that first gives it the state
/// <see cref="MailState.Bounced"/>, <see cref="MailState.Failed"/>, <see cref="MailState.Expired"/> or
/// <see cref="MailState.Uncertain"/>, and consumed in the tenant of the mail.
/// </summary>
/// <remarks>What an uncertain mail becomes later is no event; <see cref="IMailer.FindAsync"/> answers it.</remarks>
/// <example>
/// <code>
/// [ConsumeEvent]
/// public sealed class InvoiceNotDelivered(ISqlSession db) : IHandler&lt;MailUndelivered&gt; {
///     public async ValueTask&lt;Result&gt; HandleAsync(MailUndelivered e, CancellationToken ct) {
///         await db.ExecuteAsync($"UPDATE invoices SET mail_problem = {e.FailureCode} WHERE mail_id = {e.MailId}", ct);
///         return Result.Success();
///     }
/// }
/// </code>
/// </example>
public sealed record MailUndelivered : IIntegrationEvent {
    /// <summary>The mail, as <see cref="IMailer.EnqueueAsync"/> answered it.</summary>
    public required Guid MailId { get; init; }

    /// <summary>Its state.</summary>
    public required MailState State { get; init; }

    /// <summary>Why: a code of the mail service or of <see cref="MailErrorCodes"/>.</summary>
    public string? FailureCode { get; init; }

    /// <summary>What the mail was for (<see cref="MailSendOptions.OnceKey"/>).</summary>
    public string? OnceKey { get; init; }
}
