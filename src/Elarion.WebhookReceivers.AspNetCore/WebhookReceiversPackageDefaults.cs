using System.Reflection;
using Elarion.Abstractions.Hosting;
using Elarion.Webhooks;
using Microsoft.Extensions.DependencyInjection;

[assembly: AssemblyMetadata(IElarionPackageDefaults.ManifestKey, "global::Elarion.WebhookReceivers.AspNetCore.WebhookReceiversPackageDefaults")]

namespace Elarion.WebhookReceivers.AspNetCore;

/// <summary>
/// The default registration of <c>Elarion.WebhookReceivers.AspNetCore</c> (spec 0160): a host on PostgreSQL takes the webhooks of the receivers
/// its modules declare, at the URLs <c>app.MapElarion()</c> maps. Any other registers nothing, and a composed module that declares a receiver
/// then refuses the start.
/// </summary>
/// <remarks>Called by the generated composition of every host that references this package; an application does not
/// call it.</remarks>
public sealed class WebhookReceiversPackageDefaults : IElarionPackageDefaults {
    /// <inheritdoc />
    public static void Register(IElarionBuilder elarion) {
        ArgumentNullException.ThrowIfNull(elarion);
        if (elarion.Database is { Kind: ElarionDatabaseKind.PostgreSql }
            && elarion.Services.All(static descriptor => descriptor.IsKeyedService || descriptor.ServiceType != typeof(IWebhookReceivers)))
            elarion.Services.AddElarionWebhookReceivers(elarion.Configuration);
    }
}
