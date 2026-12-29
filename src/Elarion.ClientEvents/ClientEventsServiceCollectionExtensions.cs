using Elarion.Abstractions.ClientEvents;
using Elarion.Abstractions.Coordination;
using Elarion.Abstractions.Serialization;
using Elarion.ClientEvents;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

// A registration extension lives in the namespace of the type it extends (ADR-0189).
// ReSharper disable once CheckNamespace
namespace Microsoft.Extensions.DependencyInjection;

/// <summary>Registers the client-event runtime: topic catalog, publisher, and the subscriptions of the node.</summary>
public static class ClientEventsServiceCollectionExtensions {
    /// <summary>
    /// Adds the client-event services and declares topics. Additive: call once per module (a future
    /// generator emits these per-module calls); the runtime registrations are idempotent and the declared
    /// topics compose into one catalog. On a host that is set up for several nodes (<c>Elarion:SeveralNodes</c>) an event
    /// reaches the subscribers of every node.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="configure">Declares this call's topics.</param>
    /// <example>
    /// <code>
    /// services.AddElarionClientEvents(events => events
    ///     .AddTopic&lt;InvoiceChanged&gt;("invoicing.invoiceChanged", t => t.RequirePermission("invoices", Verbs.Read)));
    /// </code>
    /// </example>
    public static IServiceCollection AddElarionClientEvents(
        this IServiceCollection services, Action<ClientEventsBuilder>? configure = null) {
        ArgumentNullException.ThrowIfNull(services);

        services.AddElarionJson();
        services.AddElarionNodeHints();

        if (configure is not null) {
            var builder = new ClientEventsBuilder();
            configure(builder);
            services.AddSingleton(new ClientEventTopicRegistration(builder.Build()));
        }

        services.TryAddSingleton(static sp => new ClientEventTopicCatalog(
            sp.GetServices<ClientEventTopicRegistration>().SelectMany(static r => r.Topics)));
        // The export-facing manifest (Abstractions) the build-time schema tool resolves to emit the schema's
        // `events` block — the ClientCapabilityManifest pattern (ADR-0032).
        services.TryAddSingleton(static sp => new ClientEventTopicManifest {
            Topics = [
                .. sp.GetRequiredService<ClientEventTopicCatalog>().Topics
                    .OrderBy(static t => t.Name, StringComparer.Ordinal)
                    .Select(static t => new ClientEventTopicManifestEntry {
                        Name = t.Name, EventType = t.EventType, Module = t.Module
                    })
            ]
        });
        services.TryAddSingleton<ClientEventSubscriptionLifecycle>();
        services.TryAddSingleton<IClientEventInterest>(static sp =>
            sp.GetRequiredService<ClientEventSubscriptionLifecycle>());
        services.TryAddSingleton(static sp => new ClientEventSubscriberRegistry(
            sp.GetRequiredService<ClientEventSubscriptionLifecycle>(), sp.GetRequiredService<INodeHints>(),
            LoggerOf<ClientEventSubscriberRegistry>(sp)));
        services.TryAddSingleton<IClientEventSubscriptionSource>(static sp =>
            sp.GetRequiredService<ClientEventSubscriberRegistry>());
        services.TryAddSingleton<IClientEventPublisher>(static sp => new ClientEventPublisher(
            sp.GetRequiredService<ClientEventTopicCatalog>(), sp.GetRequiredService<IElarionJsonSerialization>(),
            sp.GetRequiredService<ClientEventSubscriberRegistry>(), sp.GetRequiredService<INodeHints>(),
            LoggerOf<ClientEventPublisher>(sp)));
        // Scoped: reads the caller from the scope's ICurrentUser (the HTTP request scope, or a dispatch
        // scope a connection adapter seeds with the connection's principal).
        services.TryAddScoped<ClientEventSubscriptionResolver>();
        return services;
    }

    private static ILogger<T> LoggerOf<T>(IServiceProvider services) {
        return services.GetService<ILogger<T>>() ?? NullLogger<T>.Instance;
    }
}
