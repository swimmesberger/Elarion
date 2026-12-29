namespace Elarion.Abstractions.Mail;

/// <summary>
/// The codes this package gives, as the error of a call or as the <see cref="MailInfo.FailureCode"/> of a mail. A mail service has
/// codes of its own beside them.
/// </summary>
public static class MailErrorCodes {
    /// <summary>The recipient is not one plain address.</summary>
    public const string InvalidRecipient = "mail.invalid_recipient";

    /// <summary>The reply address is not one plain address.</summary>
    public const string InvalidReplyTo = "mail.invalid_reply_to";

    /// <summary>The subject is empty, too long or has a control character.</summary>
    public const string InvalidSubject = "mail.invalid_subject";

    /// <summary>The mail has no text and no HTML part, or one of them has a NUL or half of a surrogate pair.</summary>
    public const string InvalidText = "mail.invalid_text";

    /// <summary>The text and the HTML part, or the files, are larger than a mail service takes.</summary>
    public const string TooLarge = "mail.too_large";

    /// <summary>There are too many files, or one has no usable name or content type.</summary>
    public const string InvalidFile = "mail.invalid_file";

    /// <summary>There are too many inline images, or one is no image of a known type or has no usable content id.</summary>
    public const string InvalidImage = "mail.invalid_image";

    /// <summary>The unsubscribe address is not <c>https</c>, too long, or has a user name.</summary>
    public const string InvalidUnsubscribe = "mail.invalid_unsubscribe";

    /// <summary>The expiry is not after the due time, or too late.</summary>
    public const string InvalidTime = "mail.invalid_time";

    /// <summary>The once-key is empty or longer than 200 characters.</summary>
    public const string InvalidOnceKey = "mail.invalid_once_key";

    /// <summary>A confidential mail has files, inline images or an unsubscribe address.</summary>
    public const string NotConfidential = "mail.not_confidential";

    /// <summary>The host protects no columns, so it keeps no confidential mail.</summary>
    public const string NoProtection = "mail.no_protection";

    /// <summary>The scope's tenant has no mail account.</summary>
    public const string NoAccount = "mail.no_account";

    /// <summary>The mail account cannot be used: it has no sender, no address or no API key.</summary>
    public const string InvalidAccount = "mail.invalid_account";

    /// <summary>The mail was not sent before it expired.</summary>
    public const string Expired = "mail.expired";

    /// <summary>A call may have reached the mail service, and no answer said whether it took the mail.</summary>
    public const string Uncertain = "mail.uncertain";

    /// <summary>The mail service could not be reached, or did not answer, until the last attempt.</summary>
    public const string NotReached = "mail.not_reached";

    /// <summary>A person settled that an uncertain mail was not sent.</summary>
    public const string SettledAsNotSent = "mail.settled_as_not_sent";

    /// <summary>The content of the mail was deleted, so it cannot be sent again.</summary>
    public const string ContentGone = "mail.content_gone";
}
