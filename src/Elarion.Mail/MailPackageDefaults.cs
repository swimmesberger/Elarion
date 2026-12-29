using System.Reflection;
using Elarion.Abstractions.Hosting;
using Elarion.Abstractions.Mail;
using Elarion.Mail;
using Microsoft.Extensions.DependencyInjection;

[assembly: AssemblyMetadata(IElarionPackageDefaults.ManifestKey, "global::Elarion.Mail.MailPackageDefaults")]

namespace Elarion.Mail;

/// <summary>
/// The default registration of <c>Elarion.Mail</c> (spec 0158): a host on a SQL database gets <see cref="IMailer"/> with the account of
/// <c>Elarion:Mail</c> as soon as something sends mails, or the module <c>Mail</c> is composed. A host without such a database registers
/// nothing, and a use then refuses the start.
/// </summary>
/// <remarks>Called by the generated composition of every host that references this package; an application does not
/// call it.</remarks>
public sealed class MailPackageDefaults : IElarionPackageDefaults {
    /// <inheritdoc />
    public static void Register(IElarionBuilder elarion) {
        ArgumentNullException.ThrowIfNull(elarion);
        if (elarion.Uses(ElarionCapability.Mail) && elarion.Database is { IsSql: true }
            && (!Has(elarion.Services, typeof(IMailer)) || Has(elarion.Services, typeof(MailTransports))))
            elarion.Services.AddElarionMail(elarion.Configuration);
    }

    // A mailer of the host's own stays. A host that called AddElarionMail itself said some options in code, and its settings count too.
    private static bool Has(IServiceCollection services, Type type) {
        return services.Any(descriptor => !descriptor.IsKeyedService && descriptor.ServiceType == type);
    }
}
