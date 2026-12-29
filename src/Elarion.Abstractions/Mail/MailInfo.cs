using System.Text.Json.Serialization;

namespace Elarion.Abstractions.Mail;

/// <summary>What is known of a mail.</summary>
public sealed record MailInfo {
    /// <summary>Its id.</summary>
    public required Guid Id { get; init; }

    /// <summary>Where it stands.</summary>
    public required MailState State { get; init; }

    /// <summary>When it was enqueued.</summary>
    public required DateTimeOffset CreatedAt { get; init; }

    /// <summary>Until when it is worth sending.</summary>
    public required DateTimeOffset ExpiresAt { get; init; }

    /// <summary>When a mail service took it, or <see langword="null"/>.</summary>
    public DateTimeOffset? AcceptedAt { get; init; }

    /// <summary>When it got a state that is an end, or <see langword="null"/>.</summary>
    public DateTimeOffset? EndedAt { get; init; }

    /// <summary>Why it did not arrive: a code of the mail service or of <see cref="MailErrorCodes"/>.</summary>
    public string? FailureCode { get; init; }

    /// <summary>The same in words, for a person who operates the application.</summary>
    public string? FailureMessage { get; init; }
}

/// <summary>
/// What the sender knows of a mail. No state says that a person saw it. It moves forward only, so news that arrives late or twice
/// changes nothing.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter<MailState>))]
public enum MailState {
    /// <summary>It waits to be sent, or to be tried again.</summary>
    Waiting,

    /// <summary>A mail service took it, and may still fail to send it.</summary>
    Accepted,

    /// <summary>A mail server took it: the one of the service, or of the relay.</summary>
    Sent,

    /// <summary>The mail server of the recipient took it.</summary>
    Delivered,

    /// <summary>The mail server of the recipient sent it back.</summary>
    Bounced,

    /// <summary>It certainly was not sent; <see cref="MailInfo.FailureCode"/> says why.</summary>
    Failed,

    /// <summary>It was not sent before it expired.</summary>
    Expired,

    /// <summary>
    /// Nobody knows whether it was sent, and nothing sends it again: a person who learned it settles it in the operations of the
    /// module <c>Mail</c>.
    /// </summary>
    Uncertain,

    /// <summary>Someone cancelled it before a service had it.</summary>
    Cancelled,

    /// <summary>The host has no mail service, in Development or in a test, and kept the mail.</summary>
    Captured
}
