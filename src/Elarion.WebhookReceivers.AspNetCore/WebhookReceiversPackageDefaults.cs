using System.Reflection;
using Elarion.Abstractions.Hosting;
using Elarion.Webhooks;
using Microsoft.Extensions.DependencyInjection;

[assembly: AssemblyMetadata(IElarionPackageDefaults.ManifestKey, "global::Elarion.WebhookReceivers.AspNetCore.WebhookReceiversPackageDefaults")]

namespace Elarion.WebhookReceivers.AspNetCore;

/// <summary>
/// The default registration of <c>Elarion.WebhookReceivers.AspNetCore</c> (spec 0160): a host on PostgreSQL takes the webhooks of the receivers
/// its modules declare, at the URLs <c>app.MapElarion()</c> maps. A host without a receiver registers nothing. Nor does one on another
/// database, and a composed module that declares a receiver then refuses the start.
/// </summary>
/// <remarks>Called by the generated composition of every host that references this package; an application does not
/// call it.</remarks>
public sealed class WebhookReceiversPackageDefaults : IElarionPackageDefaults {
    /// <inheritdoc />
    public static void Register(IElarionBuilder elarion) {
        ArgumentNullException.ThrowIfNull(elarion);
        // The receiver of Elarion.Mail is a use only when the configuration asks for it, which the build cannot see. The default of that
        // package says so, and it runs before this one, since the defaults run by name.
        if (elarion.Uses(ElarionCapability.WebhookReceivers) && elarion.Database is { Kind: ElarionDatabaseKind.PostgreSql }
            && (!Has(elarion.Services, typeof(IWebhookReceivers)) || Has(elarion.Services, typeof(WebhookReceiversOptions))))
            elarion.Services.AddElarionWebhookReceivers(elarion.Configuration);
    }

    // Receivers of the host's own stay. A host that called AddElarionWebhookReceivers itself said some options in code, and its settings
    // count too.
    private static bool Has(IServiceCollection services, Type type) {
        return services.Any(descriptor => !descriptor.IsKeyedService && descriptor.ServiceType == type);
    }
}
