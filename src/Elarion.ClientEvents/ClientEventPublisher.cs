using System.Text;
using System.Text.Json;
using Elarion.Abstractions.ClientEvents;
using Elarion.Abstractions.Coordination;
using Elarion.Abstractions.Serialization;
using Microsoft.Extensions.Logging;

namespace Elarion.ClientEvents;

/// <summary>
/// The default <see cref="IClientEventPublisher"/>: resolves the contract's topic from the catalog (an
/// unregistered type fails loud — opt-in by enumeration), checks that the scope fits the topic (a per-tenant
/// topic takes no global publish, any other topic no tenant scope), serializes the payload once via the canonical
/// JSON accessor (AOT-strict: the contract must be in a registered source-gen context), and gives the event to the
/// subscribers of the node, or sends it to every node as a hint (ADR-0300). An event of a topic that every node publishes itself
/// stays here.
/// </summary>
/// <remarks>
/// An event tells a page to query again, and that query must not get a cached answer from before the change. Between nodes the hints
/// arrive in the order in which they were sent and their commits happened, so an eviction is there first. On one node the publisher
/// waits for the evictions of the commits that are under way.
/// </remarks>
internal sealed class ClientEventPublisher(
    ClientEventTopicCatalog catalog,
    IElarionJsonSerialization serialization,
    ClientEventSubscriberRegistry subscribers,
    INodeHints hints,
    ILogger<ClientEventPublisher> logger) : IClientEventPublisher {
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
        if (topic.PublishedOnEveryNode || !hints.ReachesOtherNodes) return DeliverHereAsync(envelope, ct);

        SendToEveryNode(envelope);
        return ValueTask.CompletedTask;
    }

    private async ValueTask DeliverHereAsync(ClientEventEnvelope envelope, CancellationToken ct) {
        await hints.CatchUpAsync(ct).ConfigureAwait(false);
        subscribers.Deliver(envelope);
    }

    // This node's subscribers get it over the channel as well, so there is one order and nobody gets it twice.
    private void SendToEveryNode(ClientEventEnvelope envelope) {
        var text = ClientEventHint.Serialize(envelope);
        if (Encoding.UTF8.GetByteCount(text) > NodeHint.MaxTextBytes) {
            logger.LogError(
                "The client event '{Topic}' was not sent: it is larger than the {Limit} bytes a hint between nodes can carry. " +
                "Publish ids and let the client query again.", envelope.Topic, NodeHint.MaxTextBytes);
            return;
        }

        hints.Send(ClientEventHint.Channel, text);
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
