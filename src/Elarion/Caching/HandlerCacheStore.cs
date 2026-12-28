using System.Runtime.ExceptionServices;
using Elarion.Abstractions.Coordination;
using Microsoft.Extensions.Logging;

namespace Elarion.Caching;

/// <summary>
/// The kept results of a node, and the computations that run (ADR-0301). A computation has its slot in the map before it starts, and an
/// eviction takes slots out of the map, finished or not. So a result computed from what an eviction made old is given to those who
/// waited for it already, and to nobody else.
/// </summary>
internal sealed class HandlerCacheStore : INodeHintListener, IDisposable, IAsyncDisposable {
    // What a slot costs besides its payload and its texts: the objects, the entries of the two maps and the place in the list.
    private const int SlotOverhead = 400;
    private static readonly TimeSpan SweepInterval = TimeSpan.FromMinutes(1);

    private readonly INodeHints _hints;
    private readonly TimeProvider _time;
    private readonly ILogger _logger;
    private readonly long _limit;
    private readonly Lock _gate = new();
    private readonly Dictionary<string, Slot> _slots = new(StringComparer.Ordinal);
    private readonly Dictionary<string, HashSet<Slot>> _byTag = new(StringComparer.Ordinal);
    // The kept slots, the one used last at the front.
    private readonly LinkedList<Slot> _used = [];
    private IAsyncDisposable? _listening;
    private bool _isStarted;
    private bool _isHearing;
    private long _bytes;
    private long _lastSweep;

    public HandlerCacheStore(INodeHints hints, HandlerCacheOptions options, TimeProvider time, ILogger<HandlerCacheStore> logger) {
        (_hints, _time, _logger) = (hints, time, logger);
        _limit = options.MemoryLimitMegabytes * 1024L * 1024L;
        _lastSweep = time.GetTimestamp();
    }

    /// <summary>How much memory the kept results take.</summary>
    internal long Bytes {
        get {
            lock (_gate) return _bytes;
        }
    }

    /// <summary>How many slots there are, kept and running.</summary>
    internal int Count {
        get {
            lock (_gate) return _slots.Count;
        }
    }

    /// <summary>Whether this node hears of the changes on the others, and so may answer from what it keeps.</summary>
    internal bool IsHearing {
        get {
            lock (_gate) return _isHearing;
        }
    }

    /// <summary>
    /// The slot of <paramref name="key"/>: a kept result, a computation to wait for, or a new one that the caller has to compute and to
    /// end. <see langword="null"/> while the node does not hear of the changes on the others.
    /// </summary>
    public Slot? Enter<TState>(string key, TState state, Func<TState, string[]> tags, TimeSpan duration, out bool isNew) {
        // Listening starts with the first query that is cached: a node that caches nothing needs no connection for it.
        if (!Volatile.Read(ref _isStarted)) Start();

        lock (_gate) {
            isNew = false;
            if (!_isHearing) return null;

            var now = _time.GetTimestamp();
            if (_slots.TryGetValue(key, out var slot)) {
                if (!slot.IsKept) return slot;

                if (now < slot.ExpiresAt) {
                    _used.Remove(slot.Use);
                    _used.AddFirst(slot.Use);
                    return slot;
                }

                Remove(slot);
            }

            // From the start of the computation, whose reads may be as old as that: a kept result is never older than its duration.
            slot = new Slot(key, tags(state), now + (long)(duration.TotalSeconds * _time.TimestampFrequency));
            _slots.Add(key, slot);
            foreach (var tag in slot.Tags) {
                if (!_byTag.TryGetValue(tag, out var same)) _byTag.Add(tag, same = []);
                same.Add(slot);
            }

            isNew = true;
            return slot;
        }
    }

    /// <summary>Gives a computed result to those who wait, and keeps it unless an eviction came meanwhile or it is too large.</summary>
    public void Complete(Slot slot, byte[] payload) {
        lock (_gate) {
            if (slot.IsInMap) {
                var size = SlotOverhead + payload.Length + 2L * slot.Key.Length;
                foreach (var tag in slot.Tags) size += 2L * tag.Length;
                if (payload.Length > HandlerCacheOptions.MaxEntryBytes || size > _limit) {
                    Remove(slot);
                }
                else {
                    (slot.IsKept, slot.Size) = (true, size);
                    _bytes += size;
                    _used.AddFirst(slot.Use);
                    while (_bytes > _limit) Remove(_used.Last!.Value);
                    Sweep();
                }
            }
        }

        slot.End(new SlotResult(payload, null, null));
    }

    /// <summary>
    /// Ends a computation that leaves nothing to keep: a failed response, an exception, or, with neither, one whose caller went away,
    /// so that one of those who wait computes it.
    /// </summary>
    public void Abandon(Slot slot, object? response = null, ExceptionDispatchInfo? failure = null) {
        lock (_gate)
            if (slot.IsInMap) Remove(slot);
        slot.End(new SlotResult(null, response, failure));
    }

    /// <summary>Takes every slot out of the map that has one of <paramref name="tags"/>.</summary>
    public void Evict(IReadOnlyList<string> tags) {
        lock (_gate)
            foreach (var tag in tags)
                if (_byTag.TryGetValue(tag, out var slots))
                    foreach (var slot in slots.ToArray()) Remove(slot);
    }

    /// <inheritdoc />
    public void Received(string text) {
        if (HandlerCacheEviction.Read(text) is { } tags) {
            Evict(tags);
            return;
        }

        // A newer build evicts in a way this one does not know (FR-030). What it meant is unknown, so everything goes.
        _logger.LogDebug("An eviction could not be read; all cached results of this node are dropped.");
        lock (_gate) Clear();
    }

    /// <inheritdoc />
    public void Listening() {
        lock (_gate) {
            Clear();
            _isHearing = true;
        }
    }

    /// <inheritdoc />
    public void Interrupted() {
        lock (_gate) {
            _isHearing = false;
            Clear();
        }
    }

    public ValueTask DisposeAsync() {
        IAsyncDisposable? listening;
        lock (_gate) {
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
        var listening = _hints.Listen(HandlerCacheEviction.Channel, this);
        lock (_gate) _listening = listening;
    }

    private void Clear() {
        foreach (var slot in _slots.Values) slot.IsInMap = false;
        _slots.Clear();
        _byTag.Clear();
        _used.Clear();
        _bytes = 0;
    }

    private void Remove(Slot slot) {
        slot.IsInMap = false;
        _slots.Remove(slot.Key);
        foreach (var tag in slot.Tags)
            if (_byTag.TryGetValue(tag, out var same) && same.Remove(slot) && same.Count == 0) _byTag.Remove(tag);
        if (!slot.IsKept) return;

        _used.Remove(slot.Use);
        _bytes -= slot.Size;
    }

    // What nobody asks for again would otherwise stay until the limit is reached.
    private void Sweep() {
        if (_time.GetElapsedTime(_lastSweep) < SweepInterval) return;

        var now = _lastSweep = _time.GetTimestamp();
        foreach (var slot in _used.Where(slot => slot.ExpiresAt <= now).ToArray()) Remove(slot);
    }
}

/// <summary>One computation and, once it has ended, its result. Everything but its end is guarded by the store's lock.</summary>
internal sealed class Slot {
    private readonly TaskCompletionSource<SlotResult> _ended = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public Slot(string key, string[] tags, long expiresAt) {
        (Key, Tags, ExpiresAt) = (key, tags, expiresAt);
        Use = new LinkedListNode<Slot>(this);
    }

    public string Key { get; }

    public string[] Tags { get; }

    public long ExpiresAt { get; }

    public LinkedListNode<Slot> Use { get; }

    public bool IsInMap { get; set; } = true;

    /// <summary>Whether its computation has ended with a result that is kept.</summary>
    public bool IsKept { get; set; }

    public long Size { get; set; }

    public Task<SlotResult> Ended => _ended.Task;

    public void End(SlotResult result) {
        _ended.TrySetResult(result);
    }
}

/// <summary>How a computation ended: with a payload, a failed response or an exception, or, with none of them, without a result.</summary>
internal sealed record SlotResult(byte[]? Payload, object? Response, ExceptionDispatchInfo? Failure);
