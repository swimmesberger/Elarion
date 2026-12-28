using Elarion.Abstractions.Mail;
using Elarion.Abstractions.MultiTenancy;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.UI.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Elarion.AspNetCore.Identity;

/// <summary>
/// Sends the mails of ASP.NET Core Identity through <see cref="IMailer"/> (spec 0158, FR-055): confidential, because each has a link or a
/// code that gives access, and only as long as that link works.
/// </summary>
/// <remarks>
/// A singleton, since <c>MapIdentityApi</c> takes the sender from the root provider while it maps. So each mail gets a scope of its own, in
/// the tenant of the request, and is stored whatever becomes of the request's transaction.
/// </remarks>
internal sealed class MailerEmailSender(IServiceScopeFactory scopes, IHttpContextAccessor request,
    IOptions<DataProtectionTokenProviderOptions> tokens, TimeProvider clock, ILogger<MailerEmailSender> logger) : IEmailSender {
    // A mail waits six days at most, however long its link works.
    private static readonly TimeSpan MaxWait = TimeSpan.FromDays(6);

    /// <summary>The sender of this host: Identity's own one, which sends nothing, when the host has no <see cref="IMailer"/>.</summary>
    internal static IEmailSender Create(IServiceProvider services) {
        var logger = services.GetRequiredService<ILogger<MailerEmailSender>>();
        if (!services.GetRequiredService<IServiceProviderIsService>().IsService(typeof(IMailer))) {
            logger.LogWarning("The mails of ASP.NET Core Identity are not sent: the host has no IMailer. Reference Elarion.Mail, or register "
                + "an IEmailSender.");
            // This very type: the pages of Identity's UI show the link themselves when they find it.
            return new NoOpEmailSender();
        }

        return new MailerEmailSender(services.GetRequiredService<IServiceScopeFactory>(), services.GetRequiredService<IHttpContextAccessor>(),
            services.GetRequiredService<IOptions<DataProtectionTokenProviderOptions>>(),
            services.GetService<TimeProvider>() ?? TimeProvider.System, logger);
    }

    public async Task SendEmailAsync(string email, string subject, string htmlMessage) {
        var tenant = request.HttpContext?.RequestServices.GetService<ITenantContext>()?.TenantId;
        await using var scope = scopes.CreateAsyncScope();
        using var entered = tenant is null ? null : scope.ServiceProvider.GetRequiredService<ITenantContext>().Scope(tenant);
        var works = tokens.Value.TokenLifespan;
        var mail = await scope.ServiceProvider.GetRequiredService<IMailer>().EnqueueAsync(
            new OutgoingMail { To = email, Subject = subject, Html = htmlMessage, Confidential = true },
            new MailSendOptions { ExpiresAt = works < MaxWait ? clock.GetUtcNow() + works : null }).ConfigureAwait(false);
        if (mail.IsSuccess) return;
        // An answer that differs for such an address would tell a stranger that the account exists.
        if (mail.Error.Code == MailErrorCodes.InvalidRecipient)
            logger.LogWarning("A mail of ASP.NET Core Identity was not sent: the account has no valid address.");
        else
            throw new InvalidOperationException($"A mail of ASP.NET Core Identity was refused ({mail.Error.Code}): {mail.Error.Message}");
    }
}
