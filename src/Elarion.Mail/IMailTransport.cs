using Elarion.Abstractions;
using Elarion.Abstractions.Mail;

namespace Elarion.Mail;

/// <summary>
/// One call to a mail service. The package has those for Resend and for a relay; a host registers its own to send in another way, for
/// example over SMTP.
/// </summary>
/// <remarks>
/// It says honestly what it knows: an answer that leaves open whether the service has the mail is <see cref="MailSendResult.NoAnswer"/>.
/// What it does not know decides whether a person gets a mail twice. It does not try again; the package does.
/// </remarks>
/// <example>
/// <code>
/// public sealed class SmtpTransport(SmtpSettings settings) : IMailTransport {
///     public TimeSpan? KeyLifetime =&gt; TimeSpan.Zero;                    // SMTP knows no key: a mail in doubt is not sent again
///
///     public async ValueTask&lt;MailSendResult&gt; SendAsync(MailAccount account, MailToSend mail, CancellationToken ct) {
///         // … connects first, and answers NotReached when that fails
///         return MailSendResult.Taken(MailReceipt.Final(MailState.Sent));
///     }
/// }
///
/// services.AddSingleton&lt;IMailTransport, SmtpTransport&gt;();
/// </code>
/// </example>
public interface IMailTransport {
    /// <summary>
    /// How long the service remembers the key of a mail, so that a second call with it sends no second mail: <see langword="null"/> for
    /// good, <see cref="TimeSpan.Zero"/> for a service without keys, whose mails in doubt become <see cref="MailState.Uncertain"/>.
    /// </summary>
    TimeSpan? KeyLifetime { get; }

    /// <summary>
    /// Whether the service looks up the key before it checks anything else. A refusal then says that no earlier call was taken either.
    /// </summary>
    bool ChecksKeyFirst => false;

    /// <summary>Sends the mail, once.</summary>
    ValueTask<MailSendResult> SendAsync(MailAccount account, MailToSend mail, CancellationToken ct);

    /// <summary>
    /// Asks what became of a mail the service took. Needed only with <see cref="MailReceipts.Poll"/>, which an own transport has when
    /// <c>Elarion:Mail:Receipts</c> or its account says so.
    /// </summary>
    ValueTask<MailReceiptResult> GetReceiptAsync(MailAccount account, string serviceMailId, CancellationToken ct) {
        return new ValueTask<MailReceiptResult>(MailReceiptResult.NotRead("The mail transport has no receipts."));
    }
}

/// <summary>A mail as every attempt sends it: nothing of it changes from one to the next.</summary>
public sealed record MailToSend {
    /// <summary>The id of the mail, the same in every attempt: the key for the service.</summary>
    public required Guid Id { get; init; }

    /// <summary>The recipient's address.</summary>
    public required string To { get; init; }

    /// <summary>The sender, unless the account has none.</summary>
    public string? From { get; init; }

    /// <summary>Where an answer goes.</summary>
    public string? ReplyTo { get; init; }

    /// <summary>The subject.</summary>
    public required string Subject { get; init; }

    /// <summary>The text.</summary>
    public string? Text { get; init; }

    /// <summary>The HTML part.</summary>
    public string? Html { get; init; }

    /// <summary>The files, each with a name.</summary>
    public IReadOnlyList<ElarionFile> Attachments { get; init; } = [];

    /// <summary>The images of the HTML part, each with a name.</summary>
    public IReadOnlyList<InlineImage> InlineImages { get; init; } = [];

    /// <summary>The address for the headers <c>List-Unsubscribe</c> and <c>List-Unsubscribe-Post</c>.</summary>
    public Uri? Unsubscribe { get; init; }

    /// <summary>Until when it is worth sending.</summary>
    public required DateTimeOffset ExpiresAt { get; init; }

    /// <summary>Whether the mail is confidential, so that nothing of it belongs into a log.</summary>
    public bool Confidential { get; init; }
}

/// <summary>What a call to a mail service said.</summary>
public sealed record MailSendResult {
    private MailSendResult(MailSendOutcome outcome) {
        Outcome = outcome;
    }

    /// <summary>What it means for the mail.</summary>
    public MailSendOutcome Outcome { get; }

    /// <summary>The receipt of a mail that was taken.</summary>
    public MailReceipt? Receipt { get; private init; }

    /// <summary>How long the service asks to wait.</summary>
    public TimeSpan? RetryAfter { get; private init; }

    /// <summary>The code of the service.</summary>
    public string? Code { get; private init; }

    /// <summary>What it said, for a person.</summary>
    public string? Message { get; private init; }

    /// <summary>The service has the mail.</summary>
    public static MailSendResult Taken(MailReceipt receipt) {
        ArgumentNullException.ThrowIfNull(receipt);
        return new MailSendResult(MailSendOutcome.Taken) { Receipt = receipt };
    }

    /// <summary>The service refuses the mail for good.</summary>
    public static MailSendResult Refused(string code, string? message = null) {
        return new MailSendResult(MailSendOutcome.Refused) { Code = code, Message = message };
    }

    /// <summary>The service does not take this mail now, because of itself or of the account; it did not take it.</summary>
    public static MailSendResult Forbidden(string message, string? code = null) {
        return new MailSendResult(MailSendOutcome.Forbidden) { Code = code, Message = message };
    }

    /// <summary>The service does not know the account; it did not take the mail.</summary>
    public static MailSendResult AccountRefused(string message, string? code = null) {
        return new MailSendResult(MailSendOutcome.AccountRefused) { Code = code, Message = message };
    }

    /// <summary>The account sent too much; the service did not take the mail.</summary>
    public static MailSendResult Limited(TimeSpan? retryAfter = null, string? message = null) {
        return new MailSendResult(MailSendOutcome.Limited) { RetryAfter = retryAfter, Message = message };
    }

    /// <summary>No connection existed, so the service cannot have the mail.</summary>
    public static MailSendResult NotReached(string message) {
        return new MailSendResult(MailSendOutcome.NotReached) { Message = message };
    }

    /// <summary>The service may have the mail: no answer came, or one that does not say.</summary>
    public static MailSendResult NoAnswer(string message) {
        return new MailSendResult(MailSendOutcome.NoAnswer) { Message = message };
    }

    /// <summary>The service handles a call with the same key at this moment.</summary>
    public static MailSendResult Busy(string message) {
        return new MailSendResult(MailSendOutcome.Busy) { Message = message };
    }

    /// <summary>The service has another mail under the key.</summary>
    public static MailSendResult KeyReused(string message, string? code = null) {
        return new MailSendResult(MailSendOutcome.KeyReused) { Message = message, Code = code };
    }
}

/// <summary>What the answer to a call means for the mail.</summary>
public enum MailSendOutcome {
    /// <summary>The service has it.</summary>
    Taken,

    /// <summary>The service refuses it for good.</summary>
    Refused,

    /// <summary>It is tried again in a quarter of an hour; the other mails go on.</summary>
    Forbidden,

    /// <summary>All mails of the account wait for five minutes.</summary>
    AccountRefused,

    /// <summary>All mails of the account wait as long as the service says.</summary>
    Limited,

    /// <summary>It is tried again; the service cannot have it.</summary>
    NotReached,

    /// <summary>It is tried again; the service may have it.</summary>
    NoAnswer,

    /// <summary>It is asked for again in a minute; the service may have it.</summary>
    Busy,

    /// <summary>Nobody knows what the service has under the key.</summary>
    KeyReused
}

/// <summary>What a service says of a mail it took.</summary>
public sealed record MailReceipt {
    /// <summary>The id the service has for the mail, or <see langword="null"/> when nothing can be asked about it.</summary>
    public string? ServiceMailId { get; init; }

    /// <summary>
    /// The state it says; <see langword="null"/> when the package does not know the word, which changes nothing.
    /// </summary>
    public required MailState? State { get; init; }

    /// <summary>Whether it stays so, so nobody asks again.</summary>
    public required bool IsFinal { get; init; }

    /// <summary>The code of a failure.</summary>
    public string? FailureCode { get; init; }

    /// <summary>The same in words.</summary>
    public string? FailureMessage { get; init; }

    /// <summary>Whether the recipient called the mail spam.</summary>
    public bool Complained { get; init; }

    /// <summary>The mail a person at the service sent in its place.</summary>
    public string? SentAgainAs { get; init; }

    /// <summary>A receipt that does not change any more.</summary>
    public static MailReceipt Final(MailState state, string? serviceMailId = null) {
        return new MailReceipt { State = state, IsFinal = true, ServiceMailId = serviceMailId };
    }
}

/// <summary>What asking for a receipt gave.</summary>
public sealed record MailReceiptResult {
    private MailReceiptResult() {
    }

    /// <summary>The receipt, or <see langword="null"/> when it could not be read.</summary>
    public MailReceipt? Receipt { get; private init; }

    /// <summary>Why it could not be read.</summary>
    public string? Problem { get; private init; }

    /// <summary>How long the account rests, for all its receipts.</summary>
    public TimeSpan? AccountRests { get; private init; }

    /// <summary>Whether the key may send and not read, which no later call changes.</summary>
    public bool MayNotRead { get; private init; }

    /// <summary>The receipt.</summary>
    public static MailReceiptResult Read(MailReceipt receipt) {
        ArgumentNullException.ThrowIfNull(receipt);
        return new MailReceiptResult { Receipt = receipt };
    }

    /// <summary>It could not be read now.</summary>
    /// <param name="problem">Why, for a person.</param>
    /// <param name="accountRests">How long all receipts of the account wait, when the reason is not this mail.</param>
    /// <param name="mayNotRead">Whether the key may send and not read.</param>
    public static MailReceiptResult NotRead(string problem, TimeSpan? accountRests = null, bool mayNotRead = false) {
        return new MailReceiptResult { Problem = problem, AccountRests = accountRests, MayNotRead = mayNotRead };
    }
}
