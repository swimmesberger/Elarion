using System.Collections.Concurrent;

namespace Elarion.DurableObjects;

/// <summary>
/// The wait in memory for an object that a call of this process holds (spec 0074, FR-012): a call outside a transaction
/// waits here, without a connection, and takes one only when the object is free on this node. Two nodes still meet on the
/// object's row; this only keeps the callers of one busy object from holding the connections of the whole pool.
/// </summary>
/// <remarks>
/// One semaphore per object that a call waits for or holds, created by the first and dropped by the last, so an object
/// nobody calls costs nothing.
/// </remarks>
internal sealed class DurableObjectGate {
    private readonly ConcurrentDictionary<string, Entry> _entries = new(StringComparer.Ordinal);

    /// <summary>
    /// Waits until no other call of this process holds the object, at most <paramref name="timeout"/> (none: without a
    /// limit). Answers the hold to dispose when the call ends, or <see langword="null"/> when the time ran out.
    /// </summary>
    public async ValueTask<Hold?> EnterAsync(string objectKey, TimeSpan? timeout, CancellationToken ct) {
        var entry = Join(objectKey);
        bool entered;
        try {
            entered = await entry.Semaphore.WaitAsync(timeout ?? Timeout.InfiniteTimeSpan, ct).ConfigureAwait(false);
        }
        catch {
            Leave(objectKey, entry);
            throw;
        }

        if (entered) return new Hold(this, objectKey, entry);

        Leave(objectKey, entry);
        return null;
    }

    /// <summary>How many objects a call of this process waits for or holds; for tests.</summary>
    internal int Count => _entries.Count;

    private Entry Join(string objectKey) {
        while (true) {
            var entry = _entries.GetOrAdd(objectKey, static _ => new Entry());
            lock (entry) {
                // An entry its last user dropped between the lookup and the lock is gone from the map: take a new one.
                if (entry.Removed) continue;

                entry.Users++;
                return entry;
            }
        }
    }

    private void Leave(string objectKey, Entry entry) {
        lock (entry) {
            if (--entry.Users > 0) return;

            entry.Removed = true;
            _entries.TryRemove(new KeyValuePair<string, Entry>(objectKey, entry));
        }
    }

    /// <summary>The object held by one call; disposing it lets the next call of this process in.</summary>
    internal sealed class Hold(DurableObjectGate gate, string objectKey, Entry entry) : IDisposable {
        private int _disposed;

        /// <inheritdoc />
        public void Dispose() {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;

            entry.Semaphore.Release();
            gate.Leave(objectKey, entry);
        }
    }

    internal sealed class Entry {
        public SemaphoreSlim Semaphore { get; } = new(1, 1);

        public int Users { get; set; }

        public bool Removed { get; set; }
    }
}
