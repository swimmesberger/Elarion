using System.Collections.Concurrent;
using System.Threading.Channels;
using Elarion.Abstractions.ClientEvents;
using Elarion.Abstractions.Coordination;
using Microsoft.Extensions.Logging;

namespace Elarion.ClientEvents;

/// <summary>
/// The subscribers of this node: the one place connections register (topic, scope) interest and envelopes fan out.
/// Matching is exact record equality on (topic, scope), O(subscribers) per envelope — right-sized for the 1–10-node tier
/// the framework targets.
/// </summary>
/// <remarks>
/// It listens for the events of the other nodes from its first subscriber on, so a node that serves no page reads none. A page that
/// is connected when the node begins to hear, for the first time or again, is told to query again.
/// </remarks>
internal sealed class ClientEventSubscriberRegistry(
    ClientEventSubscriptionLifecycle lifecycle,
    INodeHints hints,
    ILogger<ClientEventSubscriberRegistry> logger) : IClientEventSubscriptionSource, INodeHintListener, IDisposable, IAsyncDisposable {
    // Per-subscriber buffer: enough to absorb bursts between reads; overflow drops oldest (hints, not a queue).
    private const int SubscriberBufferCapacity = 64;

    private readonly ConcurrentDictionary<Guid, Entry> _subscribers = new();
    private readonly Lock _gate = new();
    private IAsyncDisposable? _listening;
    private bool _isStarted;

    public ClientEventSubscriptionHandle Subscribe(IReadOnlyList<ClientEventSubscription> subscriptions) {
        ArgumentNullException.ThrowIfNull(subscriptions);
        if (subscriptions.Count == 0)
            throw new ArgumentException("At least one subscription is required.", nameof(subscriptions));

        // Before the subscriber is there, so that the only node of a host, which hears at once, tells it nothing.
        if (!Volatile.Read(ref _isStarted)) Start();

        var id = Guid.CreateVersion7();
        var channel = Channel.CreateBounded<ClientEventEnvelope>(new BoundedChannelOptions(SubscriberBufferCapacity) {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true
        });
        var entry = new Entry([.. subscriptions], channel);
        _subscribers[id] = entry;
        foreach (var subscription in entry.Subscriptions) lifecycle.OnSubscribed(subscription, channel.Writer);

        return new ClientEventSubscriptionHandle(channel.Reader, () => {
            if (_subscribers.TryRemove(id, out var removed)) {
                removed.Channel.Writer.TryComplete();
                foreach (var subscription in removed.Subscriptions) lifecycle.OnUnsubscribed(subscription);
            }
        });
    }

    /// <summary>Gives <paramref name="envelope"/> to every subscriber of its topic and scope. Never waits: a slow subscriber
    /// loses its oldest events.</summary>
    public void Deliver(ClientEventEnvelope envelope) {
        ArgumentNullException.ThrowIfNull(envelope);
        var key = new ClientEventSubscription { Topic = envelope.Topic, Scope = envelope.Scope };
        foreach (var (_, entry) in _subscribers)
            if (entry.Subscriptions.Contains(key))
                entry.Channel.Writer.TryWrite(envelope);
    }

    /// <inheritdoc />
    public void Received(string text) {
        if (ClientEventHint.TryDeserialize(text, out var envelope)) Deliver(envelope!);
        else logger.LogWarning("Ignored a client event of another node that this one cannot read: it is malformed, or a newer build sent it.");
    }

    /// <inheritdoc />
    public void Listening() {
        // Every subscriber, whatever it subscribed to: events of any topic may have been missed.
        var connected = new ClientEventEnvelope {
            Id = Guid.CreateVersion7(),
            Topic = ClientEventControlEvents.Connected,
            Scope = ClientEventScope.Global,
            Payload = "{}"
        };
        foreach (var (_, entry) in _subscribers) entry.Channel.Writer.TryWrite(connected);
    }

    public ValueTask DisposeAsync() {
        IAsyncDisposable? listening;
        lock (_gate) {
            // Also when nobody has subscribed yet: whoever does so now listens no more.
            _isStarted = true;
            (listening, _listening) = (_listening, null);
        }

        return listening?.DisposeAsync() ?? ValueTask.CompletedTask;
    }

    public void Dispose() {
        // The hints forget the listener at once; only the last call of it is waited for.
        _ = DisposeAsync().AsTask();
    }

    private void Start() {
        lock (_gate) {
            if (_isStarted) return;

            _isStarted = true;
        }

        // Outside the lock: a host of one node calls Listening from within.
        var listening = hints.Listen(ClientEventHint.Channel, this);
        lock (_gate) _listening = listening;
    }

    private sealed record Entry(HashSet<ClientEventSubscription> Subscriptions, Channel<ClientEventEnvelope> Channel);
}
