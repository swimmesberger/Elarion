using Elarion.Abstractions.Coordination;

namespace Elarion.Coordination;

/// <summary>
/// Listens on one channel from the first use on, so that a node which never needs what the channel carries holds no connection
/// for it. Compiled into each package that has such a listener.
/// </summary>
internal sealed class LazyListening : IDisposable, IAsyncDisposable {
    private readonly Lock _gate = new();
    private IAsyncDisposable? _listening;
    private volatile bool _isStarted;
    private bool _isDisposed;

    /// <summary>
    /// Starts to listen, unless it has already or this is disposed. A host of one node calls
    /// <see cref="INodeHintListener.Listening"/> from within, so the caller holds no lock which that needs.
    /// </summary>
    public void Start(INodeHints hints, string channel, INodeHintListener listener) {
        if (_isStarted) return;

        lock (_gate) {
            if (_isStarted) return;

            _isStarted = true;
        }

        var listening = hints.Listen(channel, listener);
        lock (_gate)
            if (!_isDisposed) {
                _listening = listening;
                return;
            }

        // Disposed while it started.
        _ = listening.DisposeAsync().AsTask();
    }

    public ValueTask DisposeAsync() {
        IAsyncDisposable? listening;
        lock (_gate) {
            // Also when nobody has started it yet: whoever does so now listens no more.
            _isStarted = _isDisposed = true;
            (listening, _listening) = (_listening, null);
        }

        return listening?.DisposeAsync() ?? ValueTask.CompletedTask;
    }

    public void Dispose() {
        // The hints forget the listener at once; only the last call of it is waited for.
        _ = DisposeAsync().AsTask();
    }
}
