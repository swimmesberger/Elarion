using System.Text;
using System.Text.Json;
using Elarion.Abstractions.ClientEvents;
using Elarion.Abstractions.Coordination;
using Elarion.Abstractions.Serialization;
using Microsoft.Extensions.Logging;

namespace Elarion.ClientEvents;

/// <summary>
/// The default <see cref="IClientEventPublisher"/>: resolves the contract's topic from the catalog (an
/// unregistered type fails loud — opt-in by enumeration), checks that the scope fits the topic (a per-store
/// topic takes no global publish, any other topic no store's scope), serializes the payload once via the canonical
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

    // A publish nobody could receive fails loud instead of vanishing: on a per-store topic no subscriber holds the global scope, and on
    // any other topic none holds the scope of a store (ADR-0240).
    private static void EnsureScopeFits(ClientEventTopic topic, ClientEventScope scope) {
        if (topic.PerStore) {
            if (scope.Kind == ClientEventScopeKind.Global)
                throw new InvalidOperationException(
                    $"Client-event topic '{topic.Name}' is per store, so it takes ClientEventScope.InStore(StoreScope.In(services)), not " +
                    "ClientEventScope.Global: no subscriber of a per-store topic observes the global scope. Publish for the store the " +
                    "change was made in.");
            return;
        }

        if (scope.Kind is ClientEventScopeKind.Store or ClientEventScopeKind.OwnStore)
            throw new InvalidOperationException(
                $"Client-event topic '{topic.Name}' is not per store, so no subscriber can receive " +
                $"{(scope.Kind == ClientEventScopeKind.Store ? "ClientEventScope.Store(…)" : "ClientEventScope.OwnStore")}. " +
                "Declare the contract [PerStore] (or PerStore() on the topic options) to cut the topic per store, or publish for " +
                "ClientEventScope.Global, User or Resource.");
    }
}
