using System.Text.Json;
using Elarion.Abstractions.ClientEvents;
using Elarion.Abstractions.Serialization;

namespace Elarion.ClientEvents;

/// <summary>
/// The default <see cref="IClientEventPublisher"/>: resolves the contract's topic from the catalog (an
/// unregistered type fails loud — opt-in by enumeration), checks that the scope fits the topic (a per-tenant
/// topic takes no global publish, any other topic no tenant scope), serializes the payload once via the canonical
/// JSON accessor (AOT-strict: the contract must be in a registered source-gen context), and hands the
/// envelope to the broadcaster seam.
/// </summary>
internal sealed class ClientEventPublisher(
    ClientEventTopicCatalog catalog,
    IElarionJsonSerialization serialization,
    IClientEventBroadcaster broadcaster) : IClientEventPublisher {
    public ValueTask PublishAsync<TEvent>(TEvent @event, ClientEventScope scope, CancellationToken ct = default)
        where TEvent : class, IClientEvent {
        ArgumentNullException.ThrowIfNull(@event);
        var topic = catalog.GetByType(typeof(TEvent));
        EnsureScopeFits(topic, scope);
        var payload = JsonSerializer.Serialize(@event, serialization.GetTypeInfo<TEvent>());
        var envelope = new ClientEventEnvelope {
            Id = Guid.CreateVersion7(),
            Topic = topic.Name,
            Scope = scope,
            Payload = payload
        };
        return broadcaster.BroadcastAsync(envelope, ct);
    }

    // A publish nobody could receive fails loud instead of vanishing: on a per-tenant topic no subscriber holds
    // the global scope, and on any other topic none holds a tenant scope (ADR-0240).
    private static void EnsureScopeFits(ClientEventTopic topic, ClientEventScope scope) {
        if (topic.PerTenant) {
            if (scope.Kind == ClientEventScopeKind.Global)
                throw new InvalidOperationException(
                    $"Client-event topic '{topic.Name}' is per tenant, so it takes ClientEventScope.Tenant(tenantId) " +
                    "or ClientEventScope.NoTenant, not ClientEventScope.Global: no subscriber of a per-tenant topic " +
                    "observes the global scope. Publish for the tenant the event belongs to, and for " +
                    "ClientEventScope.NoTenant as well when subscribers outside the tenants should be told.");
            return;
        }

        if (scope.Kind is ClientEventScopeKind.Tenant or ClientEventScopeKind.NoTenant)
            throw new InvalidOperationException(
                $"Client-event topic '{topic.Name}' is not per tenant, so no subscriber can receive " +
                $"{(scope.Kind == ClientEventScopeKind.Tenant ? "ClientEventScope.Tenant(…)" : "ClientEventScope.NoTenant")}. " +
                "Declare the contract [PerTenant] (or PerTenant() on the topic options) to cut the topic per " +
                "tenant, or publish for ClientEventScope.Global, User or Resource.");
    }
}
