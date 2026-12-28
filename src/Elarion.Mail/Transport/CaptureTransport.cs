using System.Collections.Concurrent;
using Elarion.Abstractions.Mail;
using Microsoft.Extensions.Logging;

namespace Elarion.Mail;

/// <summary>Keeps mails instead of sending them (FR-042). A test says what it answers next.</summary>
internal sealed class CaptureTransport(MailEnvironment environment, ILogger<CaptureTransport> logger) : IMailTransport {
    private readonly ConcurrentQueue<MailTestAnswer> _answers = new();

    /// <inheritdoc />
    public TimeSpan? KeyLifetime => null;

    /// <inheritdoc />
    public ValueTask<MailSendResult> SendAsync(MailAccount account, MailToSend mail, CancellationToken ct) {
        ArgumentNullException.ThrowIfNull(mail);
        if (_answers.TryDequeue(out var answer))
            return new ValueTask<MailSendResult>(answer.State switch {
                null => MailSendResult.NoAnswer("The mail service of the test did not answer."),
                MailState.Failed => MailSendResult.Refused(answer.Code ?? "refused", "The mail service of the test refused the mail."),
                { } state => MailSendResult.Taken(MailReceipt.Final(state) with { FailureCode = answer.Code, Complained = answer.IsComplaint })
            });

        // The link of a confidential mail is what a developer needs from it. Anywhere else a log is no place for a mail.
        if (environment.CapturesByDefault)
            logger.LogInformation("A mail to {Recipient} was captured and not sent.\nSubject: {Subject}\n\n{Text}", mail.To, mail.Subject,
                mail.Text ?? mail.Html);
        else logger.LogInformation("The mail {MailId} was captured and not sent.", mail.Id);
        return new ValueTask<MailSendResult>(MailSendResult.Taken(MailReceipt.Final(MailState.Captured)));
    }

    public void AnswerNext(MailTestAnswer answer) {
        _answers.Enqueue(answer);
    }
}
