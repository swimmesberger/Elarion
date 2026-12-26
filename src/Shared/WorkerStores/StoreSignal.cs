using System.Collections.Concurrent;

namespace Elarion.WorkerStores;

/// <summary>Wakes the loop of a worker of this node, for one store or for every one.</summary>
internal class StoreSignal {
    private readonly SemaphoreSlim _signal = new(0, 1);
    private readonly ConcurrentDictionary<string, byte> _stores = new(StringComparer.Ordinal);
    private int _everyStore;

    public void SignalAll() {
        Volatile.Write(ref _everyStore, 1);
        Release();
    }

    public void Signal(string store) {
        _stores.TryAdd(store, 0);
        Release();
    }

    /// <summary>The stores to look into after a wake-up, or <see langword="null"/> for every one, also after the timeout.</summary>
    public async Task<IReadOnlyCollection<string>?> WaitAsync(TimeSpan timeout, CancellationToken ct) {
        var woken = await _signal.WaitAsync(timeout, ct).ConfigureAwait(false);
        var everyStore = Interlocked.Exchange(ref _everyStore, 0) == 1;
        var stores = new List<string>();
        foreach (var store in _stores.Keys)
            if (_stores.TryRemove(store, out _)) stores.Add(store);

        return !woken || everyStore || stores.Count == 0 ? null : stores;
    }

    private void Release() {
        if (_signal.CurrentCount != 0) return;

        try {
            _signal.Release();
        }
        catch (SemaphoreFullException) {
            // Another wake-up came first; one is enough.
        }
    }
}
