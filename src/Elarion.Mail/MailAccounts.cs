using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Options;

namespace Elarion.Mail;

/// <summary>The account of the configuration, for every mail (FR-036).</summary>
internal sealed class ConfiguredMailAccounts(IOptionsMonitor<MailOptions> options, MailTransports transports, MailEnvironment environment) : IMailAccounts {
    public ValueTask<MailAccount?> GetAsync(CancellationToken ct = default) {
        return new ValueTask<MailAccount?>(options.CurrentValue.ToAccount(transports.HasOwn, environment.CapturesByDefault));
    }
}

/// <summary>What two parts of the package have to agree on about an account.</summary>
internal static class MailAccounts {
    /// <summary>The address as it is stored and compared: no default port, lower-case host, no slash at the end.</summary>
    public static string AddressOf(MailAccount account) {
        var address = account.Address ?? (account.Service == MailService.Resend ? HttpMailTransport.ResendAddress : null);
        return address is null ? "" : address.GetComponents(UriComponents.SchemeAndServer | UriComponents.Path, UriFormat.UriEscaped).TrimEnd('/');
    }

    /// <summary>
    /// The key of the messages of an account: it has one call at a time across all nodes, and rests with this key. Mails somebody
    /// waits for in front of the screen have one of their own, so none stands behind a thousand invoices.
    /// </summary>
    public static string SendKey(MailAccount account, bool confidential) {
        return $"mail/{DigestOf(account)}{(confidential ? "/code" : "")}";
    }

    public static string ReceiptKey(MailAccount account) {
        return $"mail.receipts/{DigestOf(account)}";
    }

    private static string DigestOf(MailAccount account) {
        var text = $"{account.Service}\n{AddressOf(account)}\n{account.Name}";
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)))[..32];
    }
}
