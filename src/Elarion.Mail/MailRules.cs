using System.Net.Http.Headers;
using System.Net.Mail;
using System.Text;
using Elarion.Abstractions;
using Elarion.Abstractions.Mail;

namespace Elarion.Mail;

/// <summary>What a mail service takes (spec 0158, FR-003), checked where the module can still say so to a person.</summary>
internal static class MailRules {
    public const int MaxSubject = 512;
    public const int MaxTextBytes = 262_144;
    public const int MaxAttachments = 5;
    public const int MaxInlineImages = 10;
    public const int MaxFileBytes = 15_000_000;
    public const int MaxFileName = 255;
    public const int MaxContentId = 255;
    public const int MaxContentType = 255;
    public const int MaxUnsubscribe = 900;
    public const int MaxOnceKey = 200;

    // A relay takes seven days ahead, and clocks differ.
    public static readonly TimeSpan LongestExpiry = TimeSpan.FromDays(6);

    public static AppError? Check(OutgoingMail mail) {
        if (!IsAddress(mail.To))
            return Invalid(MailErrorCodes.InvalidRecipient, "The recipient must be one plain address, such as ada@example.com.");
        if (mail.ReplyTo is not null && !IsAddress(mail.ReplyTo))
            return Invalid(MailErrorCodes.InvalidReplyTo, "The reply address must be one plain address, such as ada@example.com.");
        if (string.IsNullOrWhiteSpace(mail.Subject) || mail.Subject.Length > MaxSubject || mail.Subject.Any(char.IsControl) || !IsText(mail.Subject))
            return Invalid(MailErrorCodes.InvalidSubject, $"The subject must be one line of at most {MaxSubject} characters.");
        if (string.IsNullOrEmpty(mail.Text) && string.IsNullOrEmpty(mail.Html))
            return Invalid(MailErrorCodes.InvalidText, "The mail has neither a text nor an HTML part.");
        if (!IsText(mail.Text) || !IsText(mail.Html))
            return Invalid(MailErrorCodes.InvalidText, "The text or the HTML part has a NUL or half of a surrogate pair.");
        if (Bytes(mail.Text) + Bytes(mail.Html) > MaxTextBytes)
            return Invalid(MailErrorCodes.TooLarge, $"The text and the HTML part have more than {MaxTextBytes} bytes together.");
        if (mail.Unsubscribe is { } unsubscribe && !IsUnsubscribe(unsubscribe))
            return Invalid(MailErrorCodes.InvalidUnsubscribe,
                $"The unsubscribe address must be an absolute https URL of at most {MaxUnsubscribe} characters, without a user name.");
        if (mail.Confidential && (mail.Attachments.Count > 0 || mail.InlineImages.Count > 0 || mail.Unsubscribe is not null))
            return Invalid(MailErrorCodes.NotConfidential, "A confidential mail has no files, no inline images and no unsubscribe address.");

        return CheckFiles(mail);
    }

    /// <summary>When the mail is due and when it expires, or what is wrong with the times.</summary>
    public static Result<(DateTimeOffset DueAt, DateTimeOffset ExpiresAt)> Times(MailSendOptions? options, DateTimeOffset now) {
        var dueAt = options?.DueAt is { } due && due > now ? Microseconds(due) : now;
        var expiresAt = options?.ExpiresAt is { } expires ? Microseconds(expires) : dueAt + LongestExpiry;
        if (expiresAt <= dueAt || expiresAt > dueAt + LongestExpiry)
            return Invalid(MailErrorCodes.InvalidTime,
                $"A mail expires after it is due, and at most {LongestExpiry.Days} days after it.");

        return (dueAt, expiresAt);
    }

    public static AppError? CheckOnceKey(string? key) {
        return key is null || (key.Length is > 0 and <= MaxOnceKey && IsText(key))
            ? null
            : Invalid(MailErrorCodes.InvalidOnceKey, $"A once-key is text of 1 to {MaxOnceKey} characters.");
    }

    /// <summary>What is wrong with an account, or <see langword="null"/>. It never names the key.</summary>
    public static string? Problem(MailAccount account) {
        if (string.IsNullOrWhiteSpace(account.Name)) return "The mail account has no name.";
        if (account.Service is MailService.Resend or MailService.Relay && string.IsNullOrWhiteSpace(account.ApiKey))
            return $"The mail account {account} has no API key.";
        if (account.ApiKey is { } key && key.Any(static c => c is <= ' ' or > '~'))
            return $"The API key of the mail account {account} has characters no key has.";
        if (account.Service == MailService.Relay && account.Address is null) return $"The mail account {account.Name} at a relay has no address.";
        if (account.Address is { } address
            && (!address.IsAbsoluteUri || (address.Scheme != Uri.UriSchemeHttps && address.Scheme != Uri.UriSchemeHttp)
                || address.Query.Length > 0 || address.Fragment.Length > 0 || address.UserInfo.Length > 0))
            return $"The address of the mail account {account.Name} must be an http or https URL without a user name and a query.";
        if (account.Receipts == MailReceipts.Webhook && account.Service != MailService.Resend)
            return $"The mail account {account} has its receipts set to Webhook, and only Resend sends such webhooks. Set them to Poll or None.";
        if (account.Service == MailService.Resend && account.From is null) return $"The mail account {account} has no sender.";
        if (account.From is { } from && !IsSender(from))
            return $"The sender of the mail account {account} must be an address, or a name with an address: Acme <billing@acme.example>.";
        if (account.ReplyTo is { } replyTo && !IsAddress(replyTo)) return $"The reply address of the mail account {account} must be one plain address.";
        return null;
    }

    /// <summary>
    /// One address without a name, in the form every service takes: no quotes, no comment, no address literal. Whether the mailbox is
    /// there is for the service to say.
    /// </summary>
    public static bool IsAddress(string? text) {
        if (text is null || text.Length > 254) return false;

        var at = text.IndexOf('@');
        if (at is < 1 or > 64 || at != text.LastIndexOf('@')) return false;

        var local = text.AsSpan(0, at);
        var domain = text[(at + 1)..];
        if (local[0] == '.' || local[^1] == '.' || local.Contains("..", StringComparison.Ordinal)) return false;
        foreach (var c in local)
            if (!char.IsLetterOrDigit(c) && !"!#$%&'*+-/=?^_`{|}~.".Contains(c))
                return false;

        // Uri knows the rules of a host name, with letters beyond ASCII; an IP address is no domain of a mailbox.
        return domain.Length > 0 && !domain.EndsWith('.') && Uri.CheckHostName(domain) == UriHostNameType.Dns;
    }

    public static bool IsSender(string text) {
        return text.Length <= 320 && !text.Any(char.IsControl) && IsText(text)
               && MailAddress.TryCreate(text, out var address) && IsAddress(address.Address);
    }

    /// <summary>Whole microseconds, as PostgreSQL stores it, so that every attempt writes the same expiry.</summary>
    public static DateTimeOffset Microseconds(DateTimeOffset time) {
        time = time.ToUniversalTime();
        return time.AddTicks(-(time.Ticks % TimeSpan.TicksPerMicrosecond));
    }

    private static AppError? CheckFiles(OutgoingMail mail) {
        if (mail.Attachments.Count > MaxAttachments)
            return Invalid(MailErrorCodes.InvalidFile, $"A mail has at most {MaxAttachments} attachments.");
        if (mail.InlineImages.Count > MaxInlineImages)
            return Invalid(MailErrorCodes.InvalidImage, $"A mail has at most {MaxInlineImages} inline images.");
        if (mail.InlineImages.Count > 0 && string.IsNullOrEmpty(mail.Html))
            return Invalid(MailErrorCodes.InvalidImage, "Inline images belong to an HTML part, and the mail has none.");

        long bytes = 0;
        foreach (var file in mail.Attachments) {
            if (!IsFileName(file.FileName))
                return Invalid(MailErrorCodes.InvalidFile,
                    $"An attachment needs a file name of at most {MaxFileName} characters, without a path.");
            if (!IsContentType(file.ContentType))
                return Invalid(MailErrorCodes.InvalidFile, $"The attachment '{file.FileName}' has no valid content type.");
            bytes += file.Bytes.Length;
        }

        var contentIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (contentId, file) in mail.InlineImages) {
            if (contentId is not { Length: > 0 and <= MaxContentId } || contentId.Any(static c => c is <= ' ' or > '~' or '<' or '>'))
                return Invalid(MailErrorCodes.InvalidImage,
                    $"The content id of an inline image has 1 to {MaxContentId} ASCII characters, without spaces and angle brackets.");
            if (!contentIds.Add(contentId))
                return Invalid(MailErrorCodes.InvalidImage, $"Two inline images have the content id '{contentId}'.");
            if (file.FileName is not null && !IsFileName(file.FileName))
                return Invalid(MailErrorCodes.InvalidImage, $"The file name of the inline image '{contentId}' has a path or is too long.");
            if (ImageExtension(file) is null)
                return Invalid(MailErrorCodes.InvalidImage, $"The inline image '{contentId}' is no PNG, JPEG, GIF or WebP image, or its content type says another one.");
            bytes += file.Bytes.Length;
        }

        return bytes > MaxFileBytes ? Invalid(MailErrorCodes.TooLarge, $"The files have more than {MaxFileBytes} bytes together.") : null;
    }

    /// <summary>The extension of an inline image by its first bytes, or <see langword="null"/> when they are not what its content type says.</summary>
    public static string? ImageExtension(ElarionFile file) {
        var bytes = file.Bytes.Span;
        return file.ContentType.ToLowerInvariant() switch {
            "image/png" when bytes.StartsWith((ReadOnlySpan<byte>)[0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]) => "png",
            "image/jpeg" when bytes.StartsWith((ReadOnlySpan<byte>)[0xFF, 0xD8, 0xFF]) => "jpg",
            "image/gif" when bytes.StartsWith("GIF87a"u8) || bytes.StartsWith("GIF89a"u8) => "gif",
            "image/webp" when bytes.Length > 12 && bytes.StartsWith("RIFF"u8) && bytes[8..].StartsWith("WEBP"u8) => "webp",
            _ => null
        };
    }

    private static bool IsFileName(string? name) {
        return name is { Length: > 0 and <= MaxFileName } && !string.IsNullOrWhiteSpace(name) && IsText(name)
               && !name.Any(static c => char.IsControl(c) || c is '/' or '\\') && name is not ("." or "..");
    }

    private static bool IsContentType(string type) {
        return type.Length <= MaxContentType && type.All(static c => c is >= ' ' and <= '~') && MediaTypeHeaderValue.TryParse(type, out _);
    }

    private static bool IsUnsubscribe(Uri uri) {
        return uri.IsAbsoluteUri && uri.Scheme == Uri.UriSchemeHttps && uri.UserInfo.Length == 0 && uri.AbsoluteUri.Length <= MaxUnsubscribe;
    }

    private static int Bytes(string? text) {
        return text is null ? 0 : Encoding.UTF8.GetByteCount(text);
    }

    // PostgreSQL stores no NUL, and half of a surrogate pair has no UTF-8.
    private static bool IsText(string? text) {
        if (text is null) return true;

        for (var index = 0; index < text.Length; index++) {
            var c = text[index];
            if (c == '\0') return false;
            if (!char.IsSurrogate(c)) continue;
            if (!char.IsHighSurrogate(c) || index + 1 == text.Length || !char.IsLowSurrogate(text[index + 1])) return false;
            index++;
        }

        return true;
    }

    private static AppError Invalid(string code, string message) {
        return AppError.Validation(message, code);
    }
}
