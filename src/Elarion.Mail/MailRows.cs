using Elarion.Abstractions;
using Elarion.Abstractions.Mail;
using Elarion.Abstractions.Protection;
using Elarion.Sql;

namespace Elarion.Mail;

/// <summary>A mail in <c>elarion_mails</c>: what is sent, and what became of it.</summary>
[SqlRecord("elarion_mails")]
internal sealed partial record MailRow {
    [SqlKey] public required Guid Id { get; init; }

    public string? TenantId { get; init; }

    public required MailState State { get; init; }

    public required string Recipient { get; init; }

    public string? Sender { get; init; }

    public string? ReplyTo { get; init; }

    /// <summary>Null in a confidential mail, as the text and the HTML part are.</summary>
    public string? Subject { get; init; }

    public string? Text { get; init; }

    public string? Html { get; init; }

    /// <summary>The subject, the text and the HTML part of a confidential mail as JSON; null once a service has it or it ended.</summary>
    public ProtectedValue? ProtectedContent { get; init; }

    public required bool Confidential { get; init; }

    public string? Unsubscribe { get; init; }

    public string? OnceKey { get; init; }

    /// <summary>The mail it sends again.</summary>
    public Guid? AgainOf { get; init; }

    /// <summary>The account that has it or may have it, from before the first call.</summary>
    public MailService? Service { get; init; }

    public string? ServiceAddress { get; init; }

    public string? ServiceAccount { get; init; }

    public string? ServiceMailId { get; init; }

    /// <summary>When the first call was made whose answer is not known.</summary>
    public DateTimeOffset? InDoubtSince { get; init; }

    public string? FailureCode { get; init; }

    public string? FailureMessage { get; init; }

    /// <summary>When nobody asked for its receipt any more.</summary>
    public DateTimeOffset? FollowEndedAt { get; init; }

    /// <summary>Why the last receipt could not be read.</summary>
    public string? FollowProblem { get; init; }

    public DateTimeOffset? ComplainedAt { get; init; }

    public string? TraceId { get; init; }

    public required DateTimeOffset CreatedAt { get; init; }

    public required DateTimeOffset ExpiresAt { get; init; }

    public DateTimeOffset? AcceptedAt { get; init; }

    public DateTimeOffset? EndedAt { get; init; }

    public MailInfo ToInfo() {
        return new MailInfo {
            Id = Id, State = State, CreatedAt = CreatedAt, ExpiresAt = ExpiresAt, AcceptedAt = AcceptedAt, EndedAt = EndedAt,
            FailureCode = FailureCode, FailureMessage = FailureMessage
        };
    }

    /// <summary>Whether <paramref name="account"/> is the one that may have it.</summary>
    public bool IsAt(MailAccount account) {
        return Service == account.Service && ServiceAddress == MailAccounts.AddressOf(account) && ServiceAccount == account.Name;
    }
}

/// <summary>What is known of a mail, without its content.</summary>
[SqlRecord("elarion_mails")]
internal sealed partial record MailStateRow {
    public required Guid Id { get; init; }

    public string? TenantId { get; init; }

    public required MailState State { get; init; }

    public required DateTimeOffset CreatedAt { get; init; }

    public required DateTimeOffset ExpiresAt { get; init; }

    public DateTimeOffset? InDoubtSince { get; init; }

    public DateTimeOffset? AcceptedAt { get; init; }

    public DateTimeOffset? EndedAt { get; init; }

    public string? FailureCode { get; init; }

    public string? FailureMessage { get; init; }

    public string? OnceKey { get; init; }

    public MailService? Service { get; init; }

    public string? ServiceAddress { get; init; }

    public string? ServiceAccount { get; init; }

    public string? ServiceMailId { get; init; }

    public DateTimeOffset? FollowEndedAt { get; init; }

    public string? FollowProblem { get; init; }

    /// <summary>Whether <paramref name="account"/> is the one that has it.</summary>
    public bool IsAt(MailAccount account) {
        return Service == account.Service && ServiceAddress == MailAccounts.AddressOf(account) && ServiceAccount == account.Name;
    }

    public MailInfo ToInfo() {
        return new MailInfo {
            Id = Id, State = State, CreatedAt = CreatedAt, ExpiresAt = ExpiresAt, AcceptedAt = AcceptedAt, EndedAt = EndedAt,
            FailureCode = FailureCode, FailureMessage = FailureMessage
        };
    }
}

/// <summary>A file of a mail in <c>elarion_mail_attachments</c>.</summary>
[SqlRecord("elarion_mail_attachments")]
internal sealed partial record MailFileRow {
    public required Guid MailId { get; init; }

    public required int Position { get; init; }

    public required string FileName { get; init; }

    public required string ContentType { get; init; }

    /// <summary>Set for an image the HTML part shows.</summary>
    public string? ContentId { get; init; }

    public required int Size { get; init; }

    public required string Sha256 { get; init; }

    /// <summary>Null once it was deleted.</summary>
    public byte[]? Content { get; init; }

    public ElarionFile ToFile() {
        return new ElarionFile(Content, ContentType) { FileName = FileName };
    }
}

/// <summary>What a confidential mail keeps protected.</summary>
internal sealed record MailContent(string Subject, string? Text, string? Html);
