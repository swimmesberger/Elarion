using System.Reflection;
using Elarion.Abstractions.Hosting;
using Elarion.Abstractions.Webhooks;
using Elarion.Webhooks;
using Elarion.Webhooks.Operations;
using Microsoft.Extensions.DependencyInjection;

[assembly: AssemblyMetadata(IElarionPackageDefaults.ManifestKey, "global::Elarion.Webhooks.WebhooksPackageDefaults")]

namespace Elarion.Webhooks;

/// <summary>
/// The default registration of <c>Elarion.Webhooks</c> (spec 0159): a host on PostgreSQL gets <see cref="IWebhookPublisher"/> with the options
/// of <c>Elarion:Webhooks</c>. Any other registers nothing, and a composed module that injects the publisher then refuses the start, as the
/// package's own module does.
/// </summary>
/// <remarks>Called by the generated composition of every host that references this package; an application does not
/// call it.</remarks>
public sealed class WebhooksPackageDefaults : IElarionPackageDefaults {
    // As the module's generated registration registers them: only when the host composes the module and has it switched on.
    private static readonly Type[] Operations = [
        typeof(ListWebhookEventTypesHandler), typeof(ListWebhookEndpointsHandler), typeof(GetWebhookEndpointHandler),
        typeof(CreateWebhookEndpointHandler), typeof(UpdateWebhookEndpointHandler), typeof(EnableWebhookEndpointHandler),
        typeof(DisableWebhookEndpointHandler), typeof(DeleteWebhookEndpointHandler), typeof(RotateWebhookSecretHandler),
        typeof(TestWebhookEndpointHandler), typeof(ReplayWebhookEndpointHandler), typeof(ListWebhookDeliveriesHandler),
        typeof(GetWebhookDeliveryHandler), typeof(ReplayWebhookDeliveryHandler)
    ];

    /// <inheritdoc />
    public static void Register(IElarionBuilder elarion) {
        ArgumentNullException.ThrowIfNull(elarion);
        if (elarion.Database is { Kind: ElarionDatabaseKind.PostgreSql }
            && elarion.Services.All(static descriptor => descriptor.IsKeyedService || descriptor.ServiceType != typeof(IWebhookPublisher)))
            elarion.Services.AddElarionWebhooks(elarion.Configuration);

        // Without PostgreSQL the module's operations have nothing to read: the start says so, and not the first call.
        if (elarion.Services.All(static descriptor => descriptor.IsKeyedService || descriptor.ServiceType != typeof(WebhookRecords)))
            foreach (var operation in Operations)
                if (elarion.Services.Any(descriptor => !descriptor.IsKeyedService && descriptor.ServiceType == operation))
                    elarion.Services.AddSingleton(new ElarionCapabilityUse {
                        Capability = ElarionCapability.Webhooks, Module = "Webhooks", Handler = operation.Name
                    });
    }
}
