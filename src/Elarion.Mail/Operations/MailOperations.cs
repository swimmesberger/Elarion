using System.ComponentModel;
using Elarion.Abstractions;
using Elarion.Abstractions.Auditing;
using Elarion.Abstractions.Mail;
using Elarion.Abstractions.Paging;
using Elarion.Abstractions.Pipeline;
using Elarion.Paging;

namespace Elarion.Mail.Operations;

/// <summary>Which mails a list takes. Every part is optional, and the parts narrow each other.</summary>
public sealed record MailFilter {
    /// <summary>The mails in one state.</summary>
    [Description("The mails in one state, such as Failed or Uncertain.")]
    public MailState? State { get; init; }

    /// <summary>The mails to one address, in the spelling it was enqueued with.</summary>
    [Description("The mails to one address.")]
    public string? Recipient { get; init; }

    /// <summary>The mails enqueued at or after this time.</summary>
    [Description("The mails enqueued at or after this time.")]
    public DateTimeOffset? CreatedFrom { get; init; }

    /// <summary>The mails enqueued before this time.</summary>
    [Description("The mails enqueued before this time.")]
    public DateTimeOffset? CreatedBefore { get; init; }
}

/// <summary>Lists the mails that match a filter, newest first, a page at a time.</summary>
public sealed record ListMails : IQuery, IKeysetPageRequest {
    /// <summary>Which mails; <see langword="null"/> for every one the caller sees.</summary>
    [Description("Which mails; leave it out for every mail.")]
    public MailFilter? Filter { get; init; }

    /// <inheritdoc />
    [Description("The endCursor of the page before, to read the page after it.")]
    public string? After { get; init; }

    /// <inheritdoc />
    [Description("The startCursor of the page after, to read the page before it.")]
    public string? Before { get; init; }

    /// <summary>How many mails a page holds: 20 unless set, at most <see cref="MailModule.MaxPageSize"/>.</summary>
    [Description("How many mails a page holds: 20 unless set, at most 100.")]
    public int Size { get; init; } = 20;
}

/// <summary>A page of mails, newest first.</summary>
public sealed record MailPage {
    /// <summary>The mails of the page, without their text.</summary>
    public required IReadOnlyList<MailSummary> Items { get; init; }

    /// <summary>The cursor of the page's first mail: send it as <see cref="ListMails.Before"/> for the page before.</summary>
    public string? StartCursor { get; init; }

    /// <summary>The cursor of the page's last mail: send it as <see cref="ListMails.After"/> for the page after.</summary>
    public string? EndCursor { get; init; }

    /// <summary>Whether older mails follow.</summary>
    public bool HasNext { get; init; }

    /// <summary>Whether newer mails precede.</summary>
    public bool HasPrevious { get; init; }
}

/// <summary>One mail, without its text.</summary>
public sealed record MailSummary {
    /// <summary>Its id, which is also the key it is sent with.</summary>
    public required Guid Id { get; init; }

    /// <summary>Where it stands.</summary>
    public required MailState State { get; init; }

    /// <summary>The recipient's address.</summary>
    public required string Recipient { get; init; }

    /// <summary>The subject; <see langword="null"/> for a confidential mail.</summary>
    public string? Subject { get; init; }

    /// <summary>Whether its content is in no answer.</summary>
    public required bool Confidential { get; init; }

    /// <summary>When it was enqueued.</summary>
    public required DateTimeOffset CreatedAt { get; init; }

    /// <summary>Until when it is worth sending.</summary>
    public required DateTimeOffset ExpiresAt { get; init; }

    /// <summary>When a mail service took it.</summary>
    public DateTimeOffset? AcceptedAt { get; init; }

    /// <summary>When it got a state that is an end.</summary>
    public DateTimeOffset? EndedAt { get; init; }

    /// <summary>When its recipient called it spam.</summary>
    public DateTimeOffset? ComplainedAt { get; init; }

    /// <summary>Why it did not arrive: a code of the mail service, or one of <see cref="MailErrorCodes"/>.</summary>
    public string? FailureCode { get; init; }

    /// <summary>The same in words.</summary>
    public string? FailureMessage { get; init; }

    /// <summary>While it waits: what it waits for.</summary>
    public MailWait? Wait { get; init; }

    /// <summary>The trace of the request that enqueued it.</summary>
    public string? TraceId { get; init; }
}

/// <summary>What a mail waits for.</summary>
public sealed record MailWait {
    /// <summary>When its next attempt may begin.</summary>
    public required DateTimeOffset Until { get; init; }

    /// <summary>The attempts that failed so far.</summary>
    public required int Attempts { get; init; }

    /// <summary>What the last attempt, or the account all mails wait for, said.</summary>
    public string? Reason { get; init; }

    /// <summary>Whether all mails of its account wait, and not this one alone.</summary>
    public bool OfAccount { get; init; }

    /// <summary>
    /// Since when the mail service may have it, because a call got no answer. It is then not cancelled, and becomes <c>Uncertain</c> when no
    /// answer comes.
    /// </summary>
    public DateTimeOffset? InDoubtSince { get; init; }
}

/// <summary>
/// Lists the mails, newest first, a page at a time: each with its state, its recipient, its subject unless it is confidential, why it did
/// not arrive, and what it waits for.
/// </summary>
[Operation(MailModule.List, Transports = MailModule.Transports)]
[Description("Lists the mails of the application that match a filter (state, recipient, time), newest first, a page at a time, with why each failed or waits.")]
[ProducesError(MailOperationErrors.MalformedCursor, ErrorKind.Validation)]
[ProducesError(MailOperationErrors.TenantRequired, ErrorKind.BusinessRule)]
internal sealed class ListMailsHandler(MailBrowser mails) : IHandler<ListMails, Result<MailPage>> {
    /// <inheritdoc />
    public async ValueTask<Result<MailPage>> HandleAsync(ListMails query, CancellationToken ct) {
        if (mails.TenantMissing() is { } missing) return missing;

        try {
            return await mails.ListAsync(query, ct).ConfigureAwait(false);
        }
        catch (MalformedCursorException) {
            return AppError.Validation("The cursor is not one this list answered.", MailOperationErrors.MalformedCursor);
        }
    }
}

/// <summary>Reads one mail.</summary>
public sealed record GetMail : IQuery {
    /// <summary>The mail's id.</summary>
    [Description("The mail's id.")]
    public required Guid Id { get; init; }
}

/// <summary>One mail with its content.</summary>
public sealed record MailDetails {
    /// <summary>The mail, as the list shows it.</summary>
    public required MailSummary Mail { get; init; }

    /// <summary>The sender; <see langword="null"/> where the mail service sets it.</summary>
    public string? Sender { get; init; }

    /// <summary>Where an answer goes.</summary>
    public string? ReplyTo { get; init; }

    /// <summary>The text; <see langword="null"/> for a confidential mail.</summary>
    public string? Text { get; init; }

    /// <summary>
    /// The HTML part; <see langword="null"/> for a confidential mail. A page shows it only in a frame without scripts that loads nothing
    /// (<c>&lt;iframe sandbox&gt;</c>).
    /// </summary>
    public string? Html { get; init; }

    /// <summary>The files and the images of the HTML part.</summary>
    public required IReadOnlyList<MailFile> Files { get; init; }

    /// <summary>The address of the unsubscribe button.</summary>
    public string? Unsubscribe { get; init; }

    /// <summary>The once-key it was enqueued with.</summary>
    public string? OnceKey { get; init; }

    /// <summary>The mail it sends again.</summary>
    public Guid? AgainOf { get; init; }

    /// <summary>The mail that sends it again.</summary>
    public Guid? SentAgainAs { get; init; }

    /// <summary>The mail service that has it or may have it.</summary>
    public MailService? Service { get; init; }

    /// <summary>The name of the account there.</summary>
    public string? ServiceAccount { get; init; }

    /// <summary>The id the service has for it.</summary>
    public string? ServiceMailId { get; init; }

    /// <summary>Whether the application still asks the service what became of it.</summary>
    public required bool IsFollowed { get; init; }

    /// <summary>Why its receipt could not be read the last time.</summary>
    public string? FollowProblem { get; init; }

    /// <summary>Whether <c>mail.sendAgain</c> has something to send; it may still find out that the mail was sent.</summary>
    public required bool CanBeSentAgain { get; init; }
}

/// <summary>A file of a mail.</summary>
public sealed record MailFile {
    /// <summary>Its name.</summary>
    public required string FileName { get; init; }

    /// <summary>Its content type.</summary>
    public required string ContentType { get; init; }

    /// <summary>Its size in bytes.</summary>
    public required int Size { get; init; }

    /// <summary>Its SHA-256 in lowercase hexadecimal.</summary>
    public required string Sha256 { get; init; }

    /// <summary>The content id of an image the HTML part shows.</summary>
    public string? ContentId { get; init; }

    /// <summary>Whether its content was deleted, as it is once the mail was sent.</summary>
    public required bool IsDeleted { get; init; }
}

/// <summary>Reads one mail: what the list shows, its text and HTML part unless it is confidential, its files by name, and where it is.</summary>
[Operation(MailModule.Get, Transports = MailModule.Transports)]
[Description("Reads one mail by its id: its state, why it failed or waits, its text unless it is confidential, the names of its files, and the mail service that has it.")]
[ProducesError(MailOperationErrors.NotFound, ErrorKind.NotFound)]
[ProducesError(MailOperationErrors.TenantRequired, ErrorKind.BusinessRule)]
internal sealed class GetMailHandler(MailBrowser mails) : IHandler<GetMail, Result<MailDetails>> {
    /// <inheritdoc />
    public async ValueTask<Result<MailDetails>> HandleAsync(GetMail query, CancellationToken ct) {
        if (mails.TenantMissing() is { } missing) return missing;
        return await mails.FindAsync(query.Id, ct).ConfigureAwait(false) is { } found ? found : MailRepairs.NoSuchMail(query.Id);
    }
}

/// <summary>Sends a mail again that did not arrive.</summary>
public sealed record SendMailAgain : ICommand {
    /// <summary>The mail's id.</summary>
    [Description("The id of a mail that is Failed, Expired or Bounced.")]
    public required Guid Id { get; init; }
}

/// <summary>What <c>mail.sendAgain</c> did.</summary>
public sealed record MailSentAgain {
    /// <summary>The mail that goes out now.</summary>
    public required Guid Id { get; init; }

    /// <summary>Its state.</summary>
    public required MailState State { get; init; }

    /// <summary><c>Added</c>, or <c>AlreadyEnqueued</c> when the mail was sent again before.</summary>
    public required EnqueuedMailOutcome Outcome { get; init; }
}

/// <summary>
/// Sends a mail again that is <c>Failed</c>, <c>Expired</c> or <c>Bounced</c>: a new mail with the same content and files, a key of its own
/// and six days. A mail is sent again once; another call answers the mail that exists. When a mail service had the mail, it is asked first,
/// and nothing is sent when the mail went out in the meantime or the service does not say.
/// </summary>
[Operation(MailModule.SendAgain, Transports = MailModule.Transports)]
[Auditable(RequiresTrail = false)]
[NoTransaction]
[Description("Sends a mail again that failed, expired or bounced, as a new mail. Asks the mail service first whether it was sent meanwhile. A second call answers the mail that exists.")]
[ProducesError(MailOperationErrors.NotFound, ErrorKind.NotFound)]
[ProducesError(MailOperationErrors.TenantRequired, ErrorKind.BusinessRule)]
[ProducesError(MailOperationErrors.NotUndelivered, ErrorKind.BusinessRule)]
[ProducesError(MailOperationErrors.SentMeanwhile, ErrorKind.BusinessRule)]
[ProducesError(MailOperationErrors.ReceiptUnknown, ErrorKind.BusinessRule)]
[ProducesError(MailErrorCodes.Uncertain, ErrorKind.BusinessRule)]
[ProducesError(MailErrorCodes.ContentGone, ErrorKind.BusinessRule)]
[ProducesError(MailErrorCodes.NoAccount, ErrorKind.BusinessRule)]
[ProducesError(MailErrorCodes.InvalidAccount, ErrorKind.BusinessRule)]
internal sealed class SendMailAgainHandler(MailBrowser mails, MailRepairs repairs, IAuditScope audit) : IHandler<SendMailAgain, Result<MailSentAgain>> {
    /// <inheritdoc />
    public async ValueTask<Result<MailSentAgain>> HandleAsync(SendMailAgain command, CancellationToken ct) {
        audit.SetResourceId(command.Id.ToString());
        if (mails.TenantMissing() is { } missing) return missing;

        var sent = await repairs.SendAgainAsync(command.Id, ct).ConfigureAwait(false);
        if (!sent.IsSuccess) return sent.Error;

        audit.AddDetail("sentAs", sent.Value.Id.ToString());
        audit.AddDetail("outcome", sent.Value.Outcome.ToString());
        return new MailSentAgain { Id = sent.Value.Id, State = sent.Value.State, Outcome = sent.Value.Outcome };
    }
}

/// <summary>Says of an uncertain mail whether it was sent.</summary>
public sealed record SettleMail : ICommand {
    /// <summary>The mail's id.</summary>
    [Description("The id of a mail that is Uncertain.")]
    public required Guid Id { get; init; }

    /// <summary>Whether it was sent, as the mail service's own list or the recipient says.</summary>
    [Description("Whether the mail was sent, as the mail service's own list or the recipient says.")]
    public required bool WasSent { get; init; }
}

/// <summary>What <c>mail.settle</c> did.</summary>
public sealed record SettledMail {
    /// <summary>The state the mail has now: <c>Sent</c> or <c>Failed</c>.</summary>
    public required MailState State { get; init; }
}

/// <summary>
/// Settles an uncertain mail: a person looked it up and says whether it was sent. It becomes <c>Sent</c>, or <c>Failed</c>, which frees its
/// once-key and lets <c>mail.sendAgain</c> send it.
/// </summary>
[Operation(MailModule.Settle, Transports = MailModule.Transports)]
[Auditable(RequiresTrail = false)]
[Description("Says of an uncertain mail whether it was sent. It becomes Sent, or Failed, which allows sending it again.")]
[ProducesError(MailOperationErrors.NotFound, ErrorKind.NotFound)]
[ProducesError(MailOperationErrors.TenantRequired, ErrorKind.BusinessRule)]
[ProducesError(MailOperationErrors.NotUncertain, ErrorKind.BusinessRule)]
internal sealed class SettleMailHandler(MailBrowser mails, MailRepairs repairs, IAuditScope audit) : IHandler<SettleMail, Result<SettledMail>> {
    /// <inheritdoc />
    public async ValueTask<Result<SettledMail>> HandleAsync(SettleMail command, CancellationToken ct) {
        audit.SetResourceId(command.Id.ToString());
        if (mails.TenantMissing() is { } missing) return missing;

        var settled = await repairs.SettleAsync(command.Id, command.WasSent, ct).ConfigureAwait(false);
        if (!settled.IsSuccess) return settled.Error;

        audit.AddDetail("state", settled.Value.ToString());
        return new SettledMail { State = settled.Value };
    }
}

/// <summary>Cancels a mail that waits.</summary>
public sealed record CancelMail : ICommand {
    /// <summary>The mail's id.</summary>
    [Description("The mail's id.")]
    public required Guid Id { get; init; }
}

/// <summary>What <c>mail.cancel</c> did.</summary>
public sealed record CancelledMail {
    /// <summary>Whether the mail is never sent. False when it was sent, ended, or may be on its way.</summary>
    public required bool WasCancelled { get; init; }

    /// <summary>The state the mail has now.</summary>
    public required MailState State { get; init; }
}

/// <summary>Cancels a mail that waits: what <see cref="IMailer.CancelAsync"/> does, and its answer.</summary>
[Operation(MailModule.Cancel, Transports = MailModule.Transports)]
[Auditable(RequiresTrail = false)]
[Description("Cancels a mail that waits. Answers whether it is never sent: a mail that a service has or may have is not cancelled.")]
[ProducesError(MailOperationErrors.NotFound, ErrorKind.NotFound)]
[ProducesError(MailOperationErrors.TenantRequired, ErrorKind.BusinessRule)]
internal sealed class CancelMailHandler(MailBrowser mails, Mailer mailer, MailRecords records, IAuditScope audit)
    : IHandler<CancelMail, Result<CancelledMail>> {
    /// <inheritdoc />
    public async ValueTask<Result<CancelledMail>> HandleAsync(CancelMail command, CancellationToken ct) {
        audit.SetResourceId(command.Id.ToString());
        if (mails.TenantMissing() is { } missing) return missing;

        var wasCancelled = await mailer.CancelAsync(command.Id, ct).ConfigureAwait(false);
        if (await records.FindAsync(command.Id, ct).ConfigureAwait(false) is not { } mail) return MailRepairs.NoSuchMail(command.Id);

        audit.AddDetail("cancelled", wasCancelled ? "true" : "false");
        return new CancelledMail { WasCancelled = wasCancelled, State = mail.State };
    }
}
