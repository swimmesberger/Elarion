using System.Text.Json.Serialization;

namespace Elarion.Abstractions.Mail;

/// <summary>A mail to send (<see cref="IMailer"/>). It has a <see cref="Text"/>, an <see cref="Html"/> part, or both.</summary>
public sealed record OutgoingMail {
    /// <summary>The one address it goes to, without a name: <c>ada@example.com</c>.</summary>
    public required string To { get; init; }

    /// <summary>The subject, at most 512 characters.</summary>
    public required string Subject { get; init; }

    /// <summary>The text. With <see cref="Html"/> at most 262,144 bytes.</summary>
    public string? Text { get; init; }

    /// <summary>The HTML part, sent as it is: encode what a person entered.</summary>
    public string? Html { get; init; }

    /// <summary>Where an answer goes, without a name; the reply address of the account when it is <see langword="null"/>.</summary>
    public string? ReplyTo { get; init; }

    /// <summary>At most five files, each with a name. With the inline images at most 15,000,000 bytes.</summary>
    public IReadOnlyList<ElarionFile> Attachments { get; init; } = [];

    /// <summary>At most ten images the <see cref="Html"/> part shows as <c>&lt;img src="cid:…"&gt;</c>.</summary>
    public IReadOnlyList<InlineImage> InlineImages { get; init; } = [];

    /// <summary>
    /// The <c>https</c> address behind the unsubscribe button of the recipient's mail program, which calls it with a <c>POST</c>
    /// (RFC 8058). Who gets which mail is data of the application.
    /// </summary>
    public Uri? Unsubscribe { get; init; }

    /// <summary>
    /// For a mail with a link or a code that gives access: its content is encrypted at rest, no operation answers it, and it is
    /// deleted once a service took the mail or it ended. It has no files and no <see cref="Unsubscribe"/>.
    /// </summary>
    public bool Confidential { get; init; }
}

/// <summary>An image the HTML part of a mail shows.</summary>
/// <param name="ContentId">The name behind <c>cid:</c>, once per mail: <c>logo</c> or <c>logo@example.com</c>.</param>
/// <param name="File">A PNG, JPEG, GIF or WebP image; it needs no name.</param>
public sealed record InlineImage(string ContentId, ElarionFile File);

/// <summary>When a mail is sent, and whether it is the only one for its purpose.</summary>
public sealed record MailSendOptions {
    /// <summary>When it is sent at the earliest; now when it is <see langword="null"/>.</summary>
    public DateTimeOffset? DueAt { get; init; }

    /// <summary>
    /// Until when it is worth sending: later than <see cref="DueAt"/>, and at most six days after it, which is what it is when it is
    /// <see langword="null"/>.
    /// </summary>
    public DateTimeOffset? ExpiresAt { get; init; }

    /// <summary>
    /// What the mail is for, such as <c>invoice/4711</c>: while a mail with this key waits, was sent or may have been sent, another
    /// enqueue stores nothing and answers that one. A mail that did not arrive frees the key, so the command that runs again with a
    /// corrected address sends a new one.
    /// </summary>
    public string? OnceKey { get; init; }
}

/// <summary>What <see cref="IMailer.EnqueueAsync"/> stored or found.</summary>
/// <param name="Id">The mail's id.</param>
/// <param name="State">Its state now.</param>
/// <param name="Outcome">Whether it is new.</param>
public sealed record EnqueuedMail(Guid Id, MailState State, EnqueuedMailOutcome Outcome);

/// <summary>Whether a mail is new.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<EnqueuedMailOutcome>))]
public enum EnqueuedMailOutcome {
    /// <summary>The call stored the mail.</summary>
    Added,

    /// <summary>An earlier call with the same <see cref="MailSendOptions.OnceKey"/> had stored it; nothing changed.</summary>
    AlreadyEnqueued
}
