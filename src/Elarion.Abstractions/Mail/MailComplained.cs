using Elarion.Abstractions.Messaging;

namespace Elarion.Abstractions.Mail;

/// <summary>
/// The recipient marked a mail as spam: published once per mail, and consumed in the tenant of the mail. Only a host that takes the
/// webhooks of Resend (<c>Elarion:Mail:Receipts</c> set to <c>Webhook</c>) learns of it.
/// </summary>
/// <remarks>The mail did arrive, so this is no <see cref="MailUndelivered"/>. Send that person no more of the same kind.</remarks>
/// <example>
/// <code>
/// [ConsumeEvent]
/// public sealed class EndSubscription(ISqlSession db) : IHandler&lt;MailComplained&gt; {
///     public async ValueTask&lt;Result&gt; HandleAsync(MailComplained e, CancellationToken ct) {
///         await db.ExecuteAsync($"UPDATE subscriptions SET ended = true WHERE last_mail_id = {e.MailId}", ct);
///         return Result.Success();
///     }
/// }
/// </code>
/// </example>
public sealed record MailComplained : IIntegrationEvent {
    /// <summary>The mail, as <see cref="IMailer.EnqueueAsync"/> answered it.</summary>
    public required Guid MailId { get; init; }

    /// <summary>What the mail was for (<see cref="MailSendOptions.OnceKey"/>).</summary>
    public string? OnceKey { get; init; }
}
