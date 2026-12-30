using Elarion.Abstractions.Modules;
using Elarion.Sql;

namespace Inbox.Api.Modules.Mails;

/// <summary>The mails that came in and the drafts of their answers. Everybody of the team sees all of them, and so does an agent.</summary>
[AppModule("Mails")]
public static partial class MailsModule {
    /// <summary>The occasion that wakes agents: a mail arrived.</summary>
    public const string MailArrives = "mails.arrived";
}

/// <summary>A row of <c>mails</c>.</summary>
[SqlRecord("mails")]
public sealed partial record Mail {
    [SqlKey] public required Guid Id { get; init; }
    public required string Sender { get; init; }
    public required string Subject { get; init; }
    public required string Body { get; init; }
    public required DateTimeOffset ReceivedAt { get; init; }
}

/// <summary>A row of <c>drafts</c>: the answer to a mail, sent or not.</summary>
[SqlRecord("drafts")]
public sealed partial record Draft {
    [SqlKey] public required Guid MailId { get; init; }
    public required string Body { get; init; }

    /// <summary>The user id of who wrote it. That of an agent is the id of its service account.</summary>
    public required string WrittenBy { get; init; }

    public required DateTimeOffset WrittenAt { get; init; }
    public DateTimeOffset? SentAt { get; init; }
}
