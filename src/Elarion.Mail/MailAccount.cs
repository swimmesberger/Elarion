namespace Elarion.Mail;

/// <summary>The account a mail is sent with: a mail service, its key, and the sender.</summary>
/// <remarks>
/// The account of the configuration (<c>Elarion:Mail</c>) is one. An instance with an account per tenant answers its own through
/// <see cref="IMailAccounts"/>.
/// </remarks>
public sealed record MailAccount {
    /// <summary>What kind of service it is at.</summary>
    public required MailService Service { get; init; }

    /// <summary>
    /// What the account is called, in the log, the operations and the record of each mail. A mail that a service may have is asked for
    /// again only with the account of the same service, address and name, so it stays when the <see cref="ApiKey"/> changes.
    /// </summary>
    public required string Name { get; init; }

    /// <summary>The base address of the service, which may have a path; Resend's own when it is <see langword="null"/>.</summary>
    public Uri? Address { get; init; }

    /// <summary>The key the service knows the account by.</summary>
    public string? ApiKey { get; init; }

    /// <summary>The sender: <c>billing@acme.example</c> or <c>Acme &lt;billing@acme.example&gt;</c>. A relay fixes its own.</summary>
    public string? From { get; init; }

    /// <summary>Where an answer goes, unless the mail says it (<c>OutgoingMail.ReplyTo</c>).</summary>
    public string? ReplyTo { get; init; }

    /// <summary>How the application learns what became of a mail the service took.</summary>
    public MailReceipts Receipts { get; init; } = MailReceipts.Poll;

    /// <summary>Names the account without its key.</summary>
    public override string ToString() {
        return $"{Name} at {Service}{(Address is null ? "" : $" ({Address})")}";
    }
}

/// <summary>The kinds of mail services.</summary>
public enum MailService {
    /// <summary>Resend, or a service that behaves as it does: it forgets the key of a mail after a day.</summary>
    Resend,

    /// <summary>A relay that takes Resend's request shape, keeps the key of a mail for good and fixes the sender.</summary>
    Relay,

    /// <summary>None: the mail is kept and not sent, for development and tests.</summary>
    Capture,

    /// <summary>The <see cref="IMailTransport"/> the host registered.</summary>
    Own
}

/// <summary>How the application learns what became of a mail that a service took.</summary>
public enum MailReceipts {
    /// <summary>It asks for the receipt until that is final, for eight days at most.</summary>
    Poll,

    /// <summary>
    /// Resend tells it, by webhooks to the receiver <c>resend</c>, which the host has when <c>Elarion:Mail:Receipts</c> says so while it
    /// starts. The only way to learn of a complaint and of a bounce that comes after the delivery.
    /// </summary>
    Webhook,

    /// <summary>It does not. For a key that may only send; a mail then stays <c>Accepted</c>.</summary>
    None
}

/// <summary>
/// Answers the account for the scope. The default is that of the configuration, for every mail; an instance that serves several tenants
/// with accounts of their own registers its own implementation.
/// </summary>
/// <example>
/// <code>
/// public sealed class TenantMailAccounts(ISqlSession db, IColumnProtector protector) : IMailAccounts {
///     public async ValueTask&lt;MailAccount?&gt; GetAsync(CancellationToken ct) {
///         var row = await db.QueryFirstOrDefaultAsync&lt;MailSettings&gt;($"{MailSettings.Select} LIMIT 1", ct);
///         return row is null ? null : new MailAccount {
///             Service = MailService.Resend, Name = row.Id.ToString(), From = row.From,
///             ApiKey = protector.Unprotect($"mail.api_key/{row.Id}", row.ApiKey).Plaintext
///         };
///     }
/// }
///
/// services.AddScoped&lt;IMailAccounts, TenantMailAccounts&gt;();
/// </code>
/// </example>
public interface IMailAccounts {
    /// <summary>
    /// The account of the scope's tenant, or of the application in one without tenants; <see langword="null"/> when there is none,
    /// which refuses the enqueue. It is asked when a mail is enqueued and again before each call.
    /// </summary>
    ValueTask<MailAccount?> GetAsync(CancellationToken ct = default);
}
