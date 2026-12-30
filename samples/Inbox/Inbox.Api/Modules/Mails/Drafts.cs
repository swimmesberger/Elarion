using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using Elarion.Abstractions;
using Elarion.Abstractions.Auditing;
using Elarion.Abstractions.Identity;
using Elarion.Sql;

namespace Inbox.Api.Modules.Mails;

/// <summary>The answer was sent, so nobody changes or sends it any more.</summary>
[DeclaredError("drafts.sent", ErrorKind.BusinessRule, Message = "The answer to this mail was sent already.")]
public sealed partial record AnswerSent(Guid MailId);

/// <summary>
/// Writes the draft of an answer, or another text for it. Who may do it is the matter of the permission <c>drafts.write</c>, for a
/// person and an agent alike. A task of an agent can be tried again, so writing the same draft twice leaves one.
/// </summary>
[Operation("drafts.write")]
[Auditable]
[Description("Writes the draft of the answer to a mail, or replaces it. It sends nothing: a person reads the draft and sends it.")]
public sealed class WriteDraft(ISqlSession db, ICurrentUser user, IAuditScope audit, TimeProvider clock)
    : IHandler<WriteDraft.Command, Result<WriteDraft.Response, MailNotFound, AnswerSent>> {
    public sealed record Command : ICommand {
        [Description("The mail to answer.")] public required Guid MailId { get; init; }

        [Description("The whole answer, as it is to be sent.")]
        [StringLength(20_000, MinimumLength = 1)]
        public required string Text { get; init; }
    }

    public sealed record Response(Guid MailId);

    public async ValueTask<Result<Response, MailNotFound, AnswerSent>> HandleAsync(Command command, CancellationToken ct) {
        if (await db.FindAsync(Mail.ByKey(command.MailId), ct) is null) return new MailNotFound(command.MailId);

        var written = await db.ExecuteAsync(
            $"""
             INSERT INTO drafts (mail_id, body, written_by, written_at)
             VALUES ({command.MailId}, {command.Text}, {user.UserId}, {clock.GetUtcNow()})
             ON CONFLICT (mail_id) DO UPDATE
             SET body = excluded.body, written_by = excluded.written_by, written_at = excluded.written_at
             WHERE drafts.sent_at IS NULL
             """, ct);
        if (written == 0) return new AnswerSent(command.MailId);

        audit.SetResourceId(command.MailId.ToString());
        return new Response(command.MailId);
    }
}

/// <summary>
/// Sends the answer. Here it only notes the time; an application hands the text to its mailer. The operation leaves agents out, so
/// none can send, also when somebody gives its account the permission.
/// </summary>
[Operation("drafts.send", Transports = OperationTransports.All & ~OperationTransports.Agent)]
[Auditable]
[Description("Sends the draft of the answer to a mail.")]
public sealed class SendDraft(ISqlSession db, IAuditScope audit, TimeProvider clock)
    : IHandler<SendDraft.Command, Result<SendDraft.Response, MailNotFound, AnswerSent>> {
    public sealed record Command(Guid MailId) : ICommand;

    public sealed record Response(DateTimeOffset SentAt);

    public async ValueTask<Result<Response, MailNotFound, AnswerSent>> HandleAsync(Command command, CancellationToken ct) {
        var now = clock.GetUtcNow();
        var sent = await db.ExecuteAsync($"UPDATE drafts SET sent_at = {now} WHERE mail_id = {command.MailId} AND sent_at IS NULL", ct);
        if (sent == 0)
            return await db.FindAsync(Draft.ByKey(command.MailId), ct) is null ? new MailNotFound(command.MailId) : new AnswerSent(command.MailId);

        audit.SetResourceId(command.MailId.ToString());
        return new Response(now);
    }
}
