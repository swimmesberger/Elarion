using System.ComponentModel.DataAnnotations;
using Elarion.Abstractions;
using Elarion.Abstractions.Agents;
using Elarion.Abstractions.Messaging;
using Elarion.Sql;

namespace Inbox.Api.Modules.Mails;

/// <summary>Takes a mail in. It stands for the mail server, which an application asks or which calls it; no agent gets it.</summary>
[Operation("mails.receive", Transports = OperationTransports.Rpc)]
public sealed class ReceiveMail(ISqlSession db, IIntegrationEventBus events, TimeProvider clock)
    : IHandler<ReceiveMail.Command, Result<ReceiveMail.Response>> {
    public sealed record Command : ICommand {
        [StringLength(320, MinimumLength = 1)] public required string Sender { get; init; }
        [StringLength(200, MinimumLength = 1)] public required string Subject { get; init; }
        [StringLength(20_000, MinimumLength = 1)] public required string Body { get; init; }
    }

    public sealed record Response(Guid Id);

    public async ValueTask<Result<Response>> HandleAsync(Command command, CancellationToken ct) {
        var mail = new Mail {
            Id = Guid.CreateVersion7(), Sender = command.Sender, Subject = command.Subject, Body = command.Body, ReceivedAt = clock.GetUtcNow()
        };
        await db.InsertAsync(mail, ct);
        await events.PublishAsync(new MailArrived(mail.Id), ct);
        return new Response(mail.Id);
    }
}

/// <summary>A mail was stored. Delivered once the command that stored it has committed.</summary>
public sealed record MailArrived(Guid MailId) : IIntegrationEvent;

/// <summary>
/// The one thing an application writes to have agents hear of something it does already. It does not know which agents there are.
/// The text names the mail and quotes nothing of it, because a stranger wrote the mail: an agent reads it itself, with its own rights.
/// </summary>
[ConsumeEvent]
public sealed class AnnounceMail(IAgentOccasions occasions) : IHandler<MailArrived> {
    public async ValueTask<Result> HandleAsync(MailArrived arrived, CancellationToken ct) {
        await occasions.AnnounceAsync(MailsModule.MailArrives, $"mail {arrived.MailId}", $"The mail {arrived.MailId} arrived.", ct);
        return Result.Success();
    }
}
