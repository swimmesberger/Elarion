using Elarion.Abstractions;
using Elarion.Abstractions.Mail;
using Elarion.Abstractions.Modules;

namespace Elarion.AotHost.Invitations;

/// <summary>A mail with a link nobody else may read, and the operations the smoke test calls it with.</summary>
[AppModule("Invitations")]
public static partial class InvitationsModule;

/// <summary>Invites a person: the mail and its message in the operation's transaction, its content protected (spec 0158).</summary>
[Operation("invitations.send")]
[HttpEndpoint("invitations")]
public sealed class SendInvitation(IMailer mailer) : IHandler<SendInvitation.Command, Result<Guid>> {
    public sealed record Command(string To, string Link) : ICommand;

    public async ValueTask<Result<Guid>> HandleAsync(Command command, CancellationToken ct) {
        var mail = await mailer.EnqueueAsync(new OutgoingMail {
            To = command.To, Subject = "You are invited", Text = $"Open {command.Link}", Confidential = true
        }, new MailSendOptions { OnceKey = $"invitation/{command.To}" }, ct);
        return mail.IsSuccess ? mail.Value.Id : mail.Error;
    }
}

/// <summary>What became of the mail: a poll of its receipt finds out.</summary>
[Operation("invitations.get")]
[HttpEndpoint("invitations/{id}")]
public sealed class GetInvitation(IMailer mailer) : IHandler<GetInvitation.Query, Result<MailState>> {
    public sealed record Query(Guid Id) : IQuery;

    public async ValueTask<Result<MailState>> HandleAsync(Query query, CancellationToken ct) {
        return await mailer.FindAsync([query.Id], ct) is [{ } mail] ? mail.State : AppError.NotFound("There is no such mail.");
    }
}
