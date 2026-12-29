using Elarion.Abstractions.Hosting;

namespace Elarion.Abstractions.Mail;

/// <summary>
/// Sends mails (spec 0158, ADR-0311): the mail commits with the caller's transaction, is tried again until the mail service took
/// it, and says what became of it. The package <c>Elarion.Mail</c> implements it.
/// </summary>
/// <remarks>
/// The service, the sender and the API key belong to the host's configuration (<c>Elarion:Mail</c>) and not to the mail. A mail has
/// one recipient; one to three people is three mails, each with a fate of its own.
/// </remarks>
/// <example>
/// <code>
/// var mail = await mailer.EnqueueAsync(new OutgoingMail {
///     To = customer.Email, Subject = $"Invoice {invoice.Number}", Text = text, Html = html, Attachments = [pdf]
/// }, new MailSendOptions { OnceKey = $"invoice/{invoice.Id}" }, ct);
/// if (!mail.IsSuccess) return mail.Error;         // no valid address, or too large
/// </code>
/// </example>
[UsesCapability(ElarionCapability.Mail)]
public interface IMailer {
    /// <summary>
    /// Writes the mail on the scope's SQL session: it is sent once the caller's transaction commits, or at once outside of one.
    /// </summary>
    /// <remarks>
    /// What is sent is fixed here, with the sender and the reply address of this moment. A mail that a service would refuse is
    /// refused by this call, with an error of <see cref="MailErrorCodes"/>, and nothing is stored.
    /// </remarks>
    ValueTask<Result<EnqueuedMail>> EnqueueAsync(OutgoingMail mail, MailSendOptions? options = null, CancellationToken ct = default);

    /// <summary>
    /// What is known of the mails; one that is not there, belongs to another tenant or was deleted after its retention is left out.
    /// </summary>
    ValueTask<IReadOnlyList<MailInfo>> FindAsync(IReadOnlyCollection<Guid> ids, CancellationToken ct = default);

    /// <summary>
    /// Ends a mail that waits, so that it is never sent, and answers whether it did. One that a service has, or may have, stays as it
    /// is.
    /// </summary>
    ValueTask<bool> CancelAsync(Guid id, CancellationToken ct = default);
}
