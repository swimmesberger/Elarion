using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Elarion.Mail;

/// <summary>The transport of each kind of service.</summary>
internal sealed class MailTransports(IHttpClientFactory clients, TimeProvider time, CaptureTransport capture, IServiceProvider services) {
    private readonly HttpMailTransport _resend = new(MailService.Resend, clients, time);
    private readonly HttpMailTransport _relay = new(MailService.Relay, clients, time);

    // Not resolved here: a transport may be made of services that are not ready while the host is built.
    public bool HasOwn { get; } = services.GetService<IServiceProviderIsService>()?.IsService(typeof(IMailTransport)) == true;

    /// <summary>The transport of an account; that of the host in the scope of the call.</summary>
    public IMailTransport For(MailAccount account, IServiceProvider scope) {
        return account.Service switch {
            MailService.Resend => _resend,
            MailService.Relay => _relay,
            MailService.Capture => capture,
            _ => scope.GetService<IMailTransport>()
                 ?? throw new InvalidOperationException(
                     $"The mail account {account} is at a transport of the host's own, and the host registers no IMailTransport.")
        };
    }
}

/// <summary>What the environment of the host decides.</summary>
internal sealed class MailEnvironment(IHostEnvironment? environment = null) {
    /// <summary>In Development a host without a mail service keeps its mails, and their text is in the log.</summary>
    public bool CapturesByDefault { get; } = environment?.IsDevelopment() == true;
}
