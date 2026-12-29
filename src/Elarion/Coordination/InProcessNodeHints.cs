using System.Collections.Concurrent;
using System.Collections.Immutable;
using Elarion.Abstractions.Coordination;
using Microsoft.Extensions.Logging;

namespace Elarion.Coordination;

/// <summary>
/// The <see cref="INodeHints"/> of a host that is one node: a hint is a call to whoever listens, on the thread that sends it.
/// It always hears itself, so <see cref="INodeHintListener.Interrupted"/> is never called.
/// </summary>
internal sealed class InProcessNodeHints(ILogger<InProcessNodeHints> logger) : INodeHints {
    /// <summary>How long <see cref="CatchUpAsync"/> waits for commits that are under way.</summary>
    internal static readonly TimeSpan CatchUpTimeout = TimeSpan.FromSeconds(2);

    // The hints whose commit is under way, so that a request that arrives now can wait for them.
    private readonly ConcurrentDictionary<Task, bool> _underWay = new();
    private readonly Lock _gate = new();
    private ImmutableArray<Subscription> _subscriptions = [];

    /// <inheritdoc />
    public bool ReachesOtherNodes => false;

    /// <inheritdoc />
    public void Send(string channel, string text) {
        NodeHint.Check(channel, text);
        // Without a lock around the calls: what one flow sends arrives in its order, and two flows have none between them.
        foreach (var subscription in _subscriptions)
            if (string.Equals(subscription.Channel, channel, StringComparison.Ordinal))
                subscription.Tell(static (listener, text) => listener.Received(text), text, logger);
    }

    /// <inheritdoc />
    public Task SendAsync(string channel, string text, Task<bool>? commit = null) {
        if (commit is null) {
            Send(channel, text);
            return Task.CompletedTask;
        }

        NodeHint.Check(channel, text);
        var sending = SendOnceAsync(channel, text, commit);
        if (sending.IsCompleted) return sending;

        _underWay[sending] = true;
        _ = sending.ContinueWith(static (ended, underWay) => ((ConcurrentDictionary<Task, bool>)underWay!).TryRemove(ended, out _),
            _underWay, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        return sending;
    }

    /// <inheritdoc />
    public IAsyncDisposable Listen(string channel, INodeHintListener listener) {
        NodeHint.CheckChannel(channel);
        ArgumentNullException.ThrowIfNull(listener);
        var subscription = new Subscription(this, channel, listener);
        lock (_gate) _subscriptions = _subscriptions.Add(subscription);
        subscription.Tell(static (listener, _) => listener.Listening(), "", logger);
        return subscription;
    }

    /// <inheritdoc />
    public ValueTask<bool> CatchUpAsync(CancellationToken cancellationToken = default) {
        return _underWay.IsEmpty ? new ValueTask<bool>(true) : WaitAsync(cancellationToken);
    }

    /// <summary>
    /// Tells every listener to look at everything: another node was at work without this one hearing of it.
    /// </summary>
    internal void LookAgain() {
        foreach (var subscription in _subscriptions)
            subscription.Tell(static (listener, _) => listener.Listening(), "", logger);
    }

    private async ValueTask<bool> WaitAsync(CancellationToken cancellationToken) {
        try {
            await Task.WhenAll(_underWay.Keys).WaitAsync(CatchUpTimeout, cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (TimeoutException) {
            return false;
        }
    }

    private async Task SendOnceAsync(string channel, string text, Task<bool> commit) {
        if (await commit.ConfigureAwait(false)) Send(channel, text);
    }

    private sealed class Subscription(InProcessNodeHints owner, string channel, INodeHintListener listener) : IAsyncDisposable {
        private volatile bool _disposed;

        public string Channel { get; } = channel;

        public void Tell(Action<INodeHintListener, string> call, string text, ILogger logger) {
            if (_disposed) return;

            try {
                call(listener, text);
            }
            catch (Exception failure) {
                // One listener's mistake is not the sender's, whose command has committed.
                logger.LogError(failure, "A listener of the hints on channel '{Channel}' failed.", Channel);
            }
        }

        public ValueTask DisposeAsync() {
            _disposed = true;
            lock (owner._gate) owner._subscriptions = owner._subscriptions.Remove(this);
            return ValueTask.CompletedTask;
        }
    }
}
