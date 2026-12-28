using System.Reflection;
using Elarion.Abstractions.Hosting;
using Elarion.Abstractions.Mail;
using Elarion.Mail;
using Elarion.Mail.Operations;
using Microsoft.Extensions.DependencyInjection;

[assembly: AssemblyMetadata(IElarionPackageDefaults.ManifestKey, "global::Elarion.Mail.MailPackageDefaults")]

namespace Elarion.Mail;

/// <summary>
/// The default registration of <c>Elarion.Mail</c> (spec 0158): a host on a SQL database gets <see cref="IMailer"/> with the account of
/// <c>Elarion:Mail</c>. A host without one registers nothing, and a composed module that injects the mailer then refuses the start.
/// </summary>
/// <remarks>Called by the generated composition of every host that references this package; an application does not
/// call it.</remarks>
public sealed class MailPackageDefaults : IElarionPackageDefaults {
    // As the module's generated registration registers them: only when the host composes the module and has it switched on.
    private static readonly Type[] Operations = [
        typeof(ListMailsHandler), typeof(GetMailHandler), typeof(SendMailAgainHandler), typeof(SettleMailHandler), typeof(CancelMailHandler)
    ];

    /// <inheritdoc />
    public static void Register(IElarionBuilder elarion) {
        ArgumentNullException.ThrowIfNull(elarion);
        if (elarion.Database is { IsSql: true }
            && elarion.Services.All(static descriptor => descriptor.IsKeyedService || descriptor.ServiceType != typeof(IMailer)))
            elarion.Services.AddElarionMail(elarion.Configuration);

        // Without a SQL database the module's operations have nothing to read: the start says so, and not the first call.
        if (elarion.Services.All(static descriptor => descriptor.IsKeyedService || descriptor.ServiceType != typeof(MailRecords)))
            foreach (var operation in Operations)
                if (elarion.Services.Any(descriptor => !descriptor.IsKeyedService && descriptor.ServiceType == operation))
                    elarion.Services.AddSingleton(new ElarionCapabilityUse {
                        Capability = ElarionCapability.Mail, Module = "Mail", Handler = operation.Name
                    });
    }
}
