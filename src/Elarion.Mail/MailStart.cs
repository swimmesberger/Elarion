using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace Elarion.Mail;

/// <summary>
/// Refuses the start of a host whose mails would go nowhere (FR-013, FR-042), before the first person waits for one. An account of an
/// <see cref="IMailAccounts"/> of the host's own is known only in the scope of a mail, so nothing is checked here.
/// </summary>
internal sealed class MailStart(IServiceScopeFactory scopes, IOptions<MailOptions> options) : IHostedService {
    /// <inheritdoc />
    public async Task StartAsync(CancellationToken cancellationToken) {
        // Reading them refuses a value of the configuration that is none.
        _ = options.Value;
        await using var scope = scopes.CreateAsyncScope();
        if (scope.ServiceProvider.GetRequiredService<IMailAccounts>() is not ConfiguredMailAccounts accounts) return;

        if (await accounts.GetAsync(cancellationToken).ConfigureAwait(false) is not { } account)
            throw new InvalidOperationException(
                $"This host sends mails and has no mail service. Set {MailOptions.SectionName}:Service to Resend or Relay with its ApiKey, or to "
                + "Capture to keep the mails without sending them, which a host in Development does without a setting. A host with a transport of its "
                + "own registers IMailTransport.");
        if (MailRules.Problem(account) is { } problem)
            throw new InvalidOperationException($"{problem} The account is that of the configuration section {MailOptions.SectionName}.");
    }

    /// <inheritdoc />
    public Task StopAsync(CancellationToken cancellationToken) {
        return Task.CompletedTask;
    }
}
