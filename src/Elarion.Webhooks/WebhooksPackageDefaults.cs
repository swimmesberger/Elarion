using System.Reflection;
using Elarion.Abstractions.Hosting;
using Elarion.Abstractions.Webhooks;
using Elarion.Webhooks;
using Microsoft.Extensions.DependencyInjection;

[assembly: AssemblyMetadata(IElarionPackageDefaults.ManifestKey, "global::Elarion.Webhooks.WebhooksPackageDefaults")]

namespace Elarion.Webhooks;

/// <summary>
/// The default registration of <c>Elarion.Webhooks</c> (spec 0159): a host on PostgreSQL gets <see cref="IWebhookPublisher"/> with the options
/// of <c>Elarion:Webhooks</c>. Any other registers nothing, and a composed module that injects the publisher then refuses the start.
/// </summary>
/// <remarks>Called by the generated composition of every host that references this package; an application does not
/// call it.</remarks>
public sealed class WebhooksPackageDefaults : IElarionPackageDefaults {
    /// <inheritdoc />
    public static void Register(IElarionBuilder elarion) {
        ArgumentNullException.ThrowIfNull(elarion);
        if (elarion.Database is { Kind: ElarionDatabaseKind.PostgreSql }
            && elarion.Services.All(static descriptor => descriptor.IsKeyedService || descriptor.ServiceType != typeof(IWebhookPublisher)))
            elarion.Services.AddElarionWebhooks(elarion.Configuration);
    }
}
