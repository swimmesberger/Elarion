using Elarion.Abstractions.Contracts;
using Elarion.Abstractions.Journals;
using Elarion.Abstractions.Messaging;
using Elarion.Abstractions.Queues;
using Elarion.Messaging;
using Elarion.Messaging.Journals;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection.Extensions;

// A registration extension lives in the namespace of the type it extends (ADR-0189).
// ReSharper disable once CheckNamespace
namespace Microsoft.Extensions.DependencyInjection;

/// <summary>DI registration for the durable integration events (ADR-0275).</summary>
public static class MessagingJournalsServiceCollectionExtensions {
    /// <summary>
    /// Registers the <see cref="IIntegrationEventBus"/> that appends an event to its journal, and every
    /// <c>[ConsumeEvent]</c> consumer as a reader of that journal with deliveries in the queue <c>events</c>.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="configuration">
    /// The host's configuration, with the sections <c>Elarion:Journals</c> and <c>Elarion:Queues</c>.
    /// </param>
    /// <remarks>
    /// A host that did not register <c>AddElarionJournals</c> or <c>AddElarionQueues</c> itself gets them here. A bus the host
    /// registered before stays.
    /// </remarks>
    public static IServiceCollection AddElarionDurableEvents(this IServiceCollection services, IConfiguration? configuration = null) {
        ArgumentNullException.ThrowIfNull(services);
        if (services.Any(static d => d.ServiceType == typeof(EventCatalog))) return services;

        if (services.All(static d => d.ServiceType != typeof(IJournalStore))) services.AddElarionJournals(configuration);
        // The host may name another bus before or after this call; then nothing is to be read for its consumers.
        services.AddSingleton(sp => new EventCatalog(
            services.LastOrDefault(static d => d.ServiceType == typeof(IIntegrationEventBus))?.ImplementationType == typeof(JournalIntegrationEventBus)
                ? sp.GetServices<EventSubscriptionDescriptor>()
                : [], sp.GetServices<JournalDescriptor>()));
        services.AddSingleton(new JournalDescriptor { Name = EventCatalog.Journal });
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IJournalConsumerSource, EventReaders>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IQueueHandlerSource, EventDeliveries>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IStoredContracts, EventStoredContracts>());
        services.TryAddScoped<IIntegrationEventBus, JournalIntegrationEventBus>();
        services.AddSingleton<IEventTestSupport, EventTestSupport>();
        return services;
    }
}
