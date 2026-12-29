using System.Reflection;
using Elarion.Abstractions.Hosting;
using Elarion.Abstractions.Webhooks;
using Elarion.Webhooks;
using Microsoft.Extensions.DependencyInjection;

[assembly: AssemblyMetadata(IElarionPackageDefaults.ManifestKey, "global::Elarion.Webhooks.WebhooksPackageDefaults")]

namespace Elarion.Webhooks;

/// <summary>
/// The default registration of <c>Elarion.Webhooks</c> (spec 0159): a host on PostgreSQL gets <see cref="IWebhookPublisher"/> with the options
/// of <c>Elarion:Webhooks</c> as soon as something sends webhooks, or the module <c>Webhooks</c> is composed. Any other host registers nothing,
/// and a use then refuses the start.
/// </summary>
/// <remarks>Called by the generated composition of every host that references this package; an application does not
/// call it.</remarks>
public sealed class WebhooksPackageDefaults : IElarionPackageDefaults {
    /// <inheritdoc />
    public static void Register(IElarionBuilder elarion) {
        ArgumentNullException.ThrowIfNull(elarion);
        if (elarion.Uses(ElarionCapability.Webhooks) && elarion.Database is { Kind: ElarionDatabaseKind.PostgreSql }
            && (!Has(elarion.Services, typeof(IWebhookPublisher)) || Has(elarion.Services, typeof(WebhooksOptions))))
            elarion.Services.AddElarionWebhooks(elarion.Configuration);
    }

    // A publisher of the host's own stays. A host that called AddElarionWebhooks itself said some options in code, and its settings count too.
    private static bool Has(IServiceCollection services, Type type) {
        return services.Any(descriptor => !descriptor.IsKeyedService && descriptor.ServiceType == type);
    }
}
