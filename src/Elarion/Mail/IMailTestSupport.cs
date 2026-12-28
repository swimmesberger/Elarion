using System.ComponentModel;
using Elarion.Abstractions.Mail;

namespace Elarion.Mail;

/// <summary>
/// What the package <c>Elarion.Testing.Sql</c> asks a mail sender for (spec 0158, FR-044), so it references none. Not for an
/// application, whose tests use <c>ElarionTestFixture.Mail</c>.
/// </summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public interface IMailTestSupport {
    /// <summary>The mails the scope's session sees, oldest first, with their content as long as it is kept.</summary>
    Task<IReadOnlyList<MailListing>> ListAsync(IServiceProvider scope, CancellationToken ct);

    /// <summary>What the capturing service answers to the next call; several are answered in turn.</summary>
    void AnswerNext(MailTestAnswer answer);
}

/// <summary>A mail as a test reads it.</summary>
/// <param name="Info">What is known of it.</param>
/// <param name="Mail">What is sent, or <see langword="null"/> once its content was deleted.</param>
/// <param name="OnceKey">Its once-key.</param>
[EditorBrowsable(EditorBrowsableState.Never)]
public sealed record MailListing(MailInfo Info, OutgoingMail? Mail, string? OnceKey);

/// <summary>What the mail service of a host under test answers to a call.</summary>
public sealed record MailTestAnswer {
    private MailTestAnswer(MailState? state, string? code) {
        State = state;
        Code = code;
    }

    /// <summary>The state the mail gets, or <see langword="null"/> when the service does not answer.</summary>
    public MailState? State { get; }

    /// <summary>The code of the failure.</summary>
    public string? Code { get; }

    /// <summary>Whether the recipient marked the mail as spam.</summary>
    public bool IsComplaint { get; private init; }

    /// <summary>The recipient's mail server sends the mail back.</summary>
    public static MailTestAnswer Bounced(string code = "bounced") {
        return new MailTestAnswer(MailState.Bounced, code);
    }

    /// <summary>The mail arrives, and the recipient marks it as spam.</summary>
    public static MailTestAnswer Complained() {
        return new MailTestAnswer(MailState.Delivered, null) { IsComplaint = true };
    }

    /// <summary>The service refuses the mail.</summary>
    public static MailTestAnswer Refused(string code) {
        return new MailTestAnswer(MailState.Failed, code);
    }

    /// <summary>The service does not answer, so the mail is in doubt and waits for its next attempt.</summary>
    public static MailTestAnswer NoAnswer() {
        return new MailTestAnswer(null, null);
    }
}
