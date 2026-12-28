using System.Collections.Concurrent;
using Elarion.Abstractions.Coordination;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Primitives;

namespace Elarion.Settings;

/// <summary>
/// The <see cref="ISettingsChangeSource"/> of every host: the watches of this node, which fire when a hint says that a setting
/// they cover changed, on whatever node (ADR-0300).
/// </summary>
/// <remarks>
/// It listens from its first watch on. When the node begins to hear, for the first time or again, every watch fires, because
/// changes may have been missed; a watcher reads through the store, so one time too many does no harm.
/// </remarks>
internal sealed class SettingsChangeSource(INodeHints hints, ILogger<SettingsChangeSource> logger)
    : ISettingsChangeSource, INodeHintListener, IDisposable, IAsyncDisposable {
    private readonly ConcurrentDictionary<(SettingsScope Scope, string Prefix), Watched> _watched = new();
    private readonly Lock _gate = new();
    private IAsyncDisposable? _listening;
    private bool _isStarted;

    /// <inheritdoc />
    /// <remarks>
    /// Each distinct pair of scope and prefix keeps one entry for the lifetime of the host: watches of the same pair share it, but
    /// a one-shot token cannot say that nobody watches any more. Watch a bounded set of scopes and prefixes, not one per user.
    /// </remarks>
    public IChangeToken Watch(SettingsScope scope, string? keyPrefix = null) {
        // Before the watch is there, so that the only node of a host, which hears at once, does not fire it.
        if (!Volatile.Read(ref _isStarted)) Start();
        return _watched.GetOrAdd((scope, keyPrefix ?? ""), static _ => new Watched()).Token;
    }

    /// <inheritdoc />
    public void Received(string text) {
        if (!SettingsChangeHint.TryRead(text, out var scope, out var key)) {
            logger.LogWarning("A hint about a changed setting cannot be read: it is malformed, or a newer build sent it. Every watcher reads again.");
            Listening();
            return;
        }

        foreach (var (watch, watched) in _watched)
            if (watch.Scope == scope && SettingsPath.IsUnderPrefix(key, watch.Prefix))
                Fire(watched);
    }

    /// <inheritdoc />
    public void Listening() {
        foreach (var watched in _watched.Values) Fire(watched);
    }

    public ValueTask DisposeAsync() {
        IAsyncDisposable? listening;
        lock (_gate) {
            // Also when nobody has watched yet: whoever does so now listens no more.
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
        var listening = hints.Listen(SettingsChangeHint.Channel, this);
        lock (_gate) _listening = listening;
    }

    private void Fire(Watched watched) {
        var changed = watched.Change();
        if (hints.ReachesOtherNodes) {
            // The callbacks are the application's, and what calls this carries the hints of the whole node: it must not wait for them.
            _ = FireAsync(changed);
            return;
        }

        try {
            // On the only node the write calls its watchers itself, so whoever wrote sees what they did.
            changed.Cancel();
        }
        catch (AggregateException failure) {
            Report(failure);
        }
    }

    private async Task FireAsync(CancellationTokenSource changed) {
        try {
            await changed.CancelAsync().ConfigureAwait(false);
        }
        catch (AggregateException failure) {
            Report(failure);
        }
    }

    // A watcher's mistake is neither the writer's, whose change is stored, nor another watcher's.
    private void Report(AggregateException failure) {
        logger.LogError(failure, "A watcher of the settings failed.");
    }

    /// <summary>What the watches of one scope and prefix share: a token that fires once, and the next one after it.</summary>
    private sealed class Watched {
        private CancellationTokenSource _change = new();

        public IChangeToken Token => new CancellationChangeToken(Volatile.Read(ref _change).Token);

        /// <summary>Puts a fresh token in place, so that a callback that watches again gets it, and returns the one to fire.</summary>
        public CancellationTokenSource Change() {
            return Interlocked.Exchange(ref _change, new CancellationTokenSource());
        }
    }
}
