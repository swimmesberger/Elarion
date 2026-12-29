using Elarion.Abstractions.Webhooks;
using Elarion.Webhooks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace Elarion.Mail;

/// <summary>
/// Refuses the start of a host whose mails would go nowhere (FR-013, FR-042), before the first person waits for one, and of one that waits
/// for webhooks nobody takes (FR-031). An account of an <see cref="IMailAccounts"/> of the host's own is known only in the scope of a mail,
/// so none is checked here.
/// </summary>
internal sealed class MailStart(IServiceScopeFactory scopes, IOptions<MailOptions> options) : IHostedService {
    /// <inheritdoc />
    public async Task StartAsync(CancellationToken cancellationToken) {
        // Reading them refuses a value of the configuration that is none.
        _ = options.Value;
        await using var scope = scopes.CreateAsyncScope();
        if (scope.ServiceProvider.GetServices<WebhookReceiverDescriptor>().Contains(ResendReceiver.Receiver)
            && scope.ServiceProvider.GetService<IWebhookReceivers>() is null)
            throw new InvalidOperationException(
                $"{MailOptions.SectionName}:Receipts is Webhook, and this host receives no webhooks, so it would never learn what became of a mail. "
                + "Reference the package Elarion.WebhookReceivers.AspNetCore in a host on PostgreSQL, or set it to Poll.");
        if (scope.ServiceProvider.GetRequiredService<IMailAccounts>() is not ConfiguredMailAccounts accounts) return;

        if (await accounts.GetAsync(cancellationToken).ConfigureAwait(false) is not { } account)
            throw new InvalidOperationException(
                $"This host sends mails and has no mail service. Set {MailOptions.SectionName}:Service to Resend or Relay with its ApiKey, or to "
                + "Capture to keep the mails without sending them, which a host in Development does without a setting. A host with a transport of its "
                + "own registers IMailTransport.");
        if (MailRules.Problem(account) is { } problem)
            throw new InvalidOperationException($"{problem} The account is that of the configuration section {MailOptions.SectionName}.");
        if (account.Receipts == MailReceipts.Webhook && !ResendReceiver.Tells(scope.ServiceProvider, account))
            throw new InvalidOperationException(
                $"The receipts of the mail account {account} are set to Webhook where the registration does not see it, so the host has no receiver "
                + $"for them. Set {MailOptions.SectionName}:Receipts in the configuration, or in the call of AddElarionMail.");
    }

    /// <inheritdoc />
    public Task StopAsync(CancellationToken cancellationToken) {
        return Task.CompletedTask;
    }
}
