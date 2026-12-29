using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;

namespace Elarion.Mail;

/// <summary>
/// The mail account of the application and how long its mails are kept. A changed value applies to the next mail, without a restart.
/// </summary>
/// <example>
/// <code>
/// "Elarion": { "Mail": { "Service": "Resend", "ApiKey": "…", "From": "Acme &lt;billing@acme.example&gt;" } }
/// "Elarion": { "Mail": { "Service": "Relay", "BaseAddress": "https://mail.acme.example/relay", "ApiKey": "…" } }
/// </code>
/// </example>
public sealed class MailOptions {
    /// <summary>The section of the host's configuration.</summary>
    public const string SectionName = "Elarion:Mail";

    /// <summary>The name of the <c>HttpClient</c> that calls the service.</summary>
    public const string HttpClientName = "Elarion.Mail";

    /// <summary>
    /// The mail service. A host in Development captures its mails without one; any other does not start, unless it registers an
    /// <see cref="IMailTransport"/> or <see cref="IMailAccounts"/> of its own.
    /// </summary>
    public MailService? Service { get; set; }

    /// <summary>The base address of a relay, which may have a path, or another one than Resend's own.</summary>
    public Uri? BaseAddress { get; set; }

    /// <summary>The API key of the service.</summary>
    public string? ApiKey { get; set; }

    /// <summary>
    /// What the account is called. Set it before the API key changes while mails wait: without a name an account is told by its key, and a
    /// mail that the old one may have is not asked for with another account.
    /// </summary>
    public string? Account { get; set; }

    /// <summary>The sender: <c>billing@acme.example</c> or <c>Acme &lt;billing@acme.example&gt;</c>. Resend needs it; a relay has its own.</summary>
    public string? From { get; set; }

    /// <summary>Where an answer goes, unless the mail says it.</summary>
    public string? ReplyTo { get; set; }

    /// <summary>
    /// How the application learns what became of a mail; <see cref="MailReceipts.Poll"/> unless set, and <see cref="MailReceipts.None"/>
    /// for a transport of the host's own. <see cref="MailReceipts.Webhook"/> needs a restart, since the host then has one more URL.
    /// </summary>
    public MailReceipts? Receipts { get; set; }

    /// <summary>How many days a mail is kept after it was enqueued; one that still waits stays.</summary>
    public int KeepDays { get; set; } = 30;

    internal MailAccount? ToAccount(bool hasOwnTransport, bool captures) {
        var service = Service ?? (hasOwnTransport ? MailService.Own : captures ? MailService.Capture : null);
        return service is not { } known
            ? null
            : new MailAccount {
                Service = known, Address = BaseAddress, ApiKey = ApiKey, From = From, ReplyTo = ReplyTo,
                // A captured mail is with nobody who could tell more, whatever the settings of production say.
                Receipts = known == MailService.Capture ? MailReceipts.None
                    : Receipts ?? (known == MailService.Own ? MailReceipts.None : MailReceipts.Poll),
                Name = !string.IsNullOrWhiteSpace(Account) ? Account
                    : string.IsNullOrEmpty(ApiKey) ? known.ToString().ToLowerInvariant()
                    : Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(ApiKey)))[..16]
            };
    }

    internal void ReadFrom(IConfiguration section) {
        Service = ReadEnum<MailService>(section, nameof(Service), "Resend, Relay or Capture", static value => value != MailService.Own) ?? Service;
        BaseAddress = Read(section, nameof(BaseAddress), "an absolute http or https address",
            static text => Uri.TryCreate(text, UriKind.Absolute, out var value) && (value.Scheme == Uri.UriSchemeHttps || value.Scheme == Uri.UriSchemeHttp)
                ? value
                : null) ?? BaseAddress;
        ApiKey = Text(section, nameof(ApiKey)) ?? ApiKey;
        Account = Text(section, nameof(Account)) ?? Account;
        From = Text(section, nameof(From)) ?? From;
        ReplyTo = Text(section, nameof(ReplyTo)) ?? ReplyTo;
        Receipts = ReadEnum<MailReceipts>(section, nameof(Receipts), "Poll, Webhook or None", static _ => true) ?? Receipts;
        KeepDays = ReadValue<int>(section, nameof(KeepDays), "a whole number from 1",
            static text => int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) && value >= 1 ? value : null) ?? KeepDays;
    }

    /// <summary>
    /// Whether a host with these settings takes the webhooks of Resend. A receiver is declared while the services are registered, so this
    /// reads two values ahead; a wrong one is refused at the start, with the others. A host without a service that captures its mails takes
    /// none, so the settings of production do not keep a developer from starting it.
    /// </summary>
    internal static bool TakesWebhooks(IConfiguration? section, Action<MailOptions>? configure, bool capturesByDefault) {
        var options = new MailOptions();
        configure?.Invoke(options);
        var service = Enum.TryParse<MailService>(section?[nameof(Service)], true, out var otherService) ? otherService : options.Service;
        var receipts = Enum.TryParse<MailReceipts>(section?[nameof(Receipts)], true, out var otherReceipts) ? otherReceipts : options.Receipts;
        return receipts == MailReceipts.Webhook && (service is null ? !capturesByDefault : service != MailService.Capture);
    }

    private static string? Text(IConfiguration section, string key) {
        return section[key] is { } text && !string.IsNullOrWhiteSpace(text) ? text.Trim() : null;
    }

    private static T? ReadEnum<T>(IConfiguration section, string key, string rule, Func<T, bool> allowed) where T : struct, Enum {
        return ReadValue<T>(section, key, rule,
            text => Enum.TryParse<T>(text, true, out var value) && Enum.IsDefined(value) && allowed(value) && !char.IsAsciiDigit(text[0]) ? value : null);
    }

    private static T? ReadValue<T>(IConfiguration section, string key, string rule, Func<string, T?> parse) where T : struct {
        return Text(section, key) is not { } text ? null : parse(text) ?? throw Refused(section, key, rule);
    }

    private static T? Read<T>(IConfiguration section, string key, string rule, Func<string, T?> parse) where T : class {
        return Text(section, key) is not { } text ? null : parse(text) ?? throw Refused(section, key, rule);
    }

    private static InvalidOperationException Refused(IConfiguration section, string key, string rule) {
        return new InvalidOperationException(
            $"The configuration value '{(section as IConfigurationSection)?.Path ?? SectionName}:{key}' must be {rule}.");
    }
}

internal sealed class MailOptionsChangeTokenSource(IConfiguration section) : IOptionsChangeTokenSource<MailOptions> {
    public string Name => Options.DefaultName;

    public IChangeToken GetChangeToken() {
        return section.GetReloadToken();
    }
}
