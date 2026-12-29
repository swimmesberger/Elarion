using Elarion.Abstractions.Journals;
using Elarion.WorkerStores;

namespace Elarion.Journals;

/// <summary>Entries of a slice, and the number up to which it has no others.</summary>
internal sealed record EntryPage(IReadOnlyList<EntryRow> Entries, long UpTo);

/// <summary>
/// A journal as a worker sees it: its last number, and its newest entries, read once for every consumer. A consumer that is
/// further behind reads pages of its own.
/// </summary>
internal sealed class WatchedJournal(string name) {
    private const int MaxEntries = JournalSteps.StepSize;
    private const int MaxCharacters = 8 * 1024 * 1024;

    private readonly List<EntryRow> _tail = [];
    private long _characters;

    public string Name => name;
    public long Last { get; set; }

    /// <summary>The part that takes its entries, with its first number.</summary>
    public (int Part, long First)? Open { get; set; }

    /// <summary>The tail has every entry above this number, up to <see cref="TailTo"/>.</summary>
    public long TailFrom { get; private set; }

    public long TailTo { get; private set; }

    /// <summary>From where the tail goes on: what it has, or the last entries when it is far behind.</summary>
    public long NextFrom => Math.Max(Math.Max(TailTo, Last - MaxEntries), (Open?.First ?? Last + 1) - 1);

    public void Append(long from, IReadOnlyList<EntryRow> entries, long to) {
        if (from != TailTo) {
            _tail.Clear();
            _characters = 0;
            TailFrom = from;
        }

        foreach (var entry in entries) {
            _tail.Add(entry);
            _characters += entry.Body.Length;
        }

        TailTo = to;
        var drop = 0;
        while (drop < _tail.Count && (_tail.Count - drop > MaxEntries || _characters > MaxCharacters)) _characters -= _tail[drop++].Body.Length;
        if (drop == 0) return;

        TailFrom = _tail[drop - 1].Number;
        _tail.RemoveRange(0, drop);
    }

    /// <summary>As when the worker has read nothing of it yet.</summary>
    public void Forget() {
        _tail.Clear();
        _characters = 0;
        (Last, Open, TailFrom, TailTo) = (0, null, 0, 0);
    }

    /// <summary>What a slice that has seen everything up to <paramref name="seen"/> finds in the tail.</summary>
    public EntryPage Read(WatchedConsumer consumer, int slice, long seen, int limit) {
        var (low, high) = (0, _tail.Count);
        while (low < high) {
            var middle = (low + high) / 2;
            if (_tail[middle].Number <= seen) low = middle + 1;
            else high = middle;
        }

        List<EntryRow> found = [];
        for (; low < _tail.Count; low++) {
            if (JournalHash.SliceOf(_tail[low].Bucket) != slice || !consumer.Takes(_tail[low])) continue;

            found.Add(_tail[low]);
            if (found.Count == limit) return new EntryPage(found, _tail[low].Number);
        }

        return new EntryPage(found, TailTo);
    }
}

/// <summary>A consumer as a worker runs it.</summary>
internal sealed class WatchedConsumer(JournalConsumerDescriptor descriptor, WatchedJournal journal) {
    private readonly HashSet<string>? _names = descriptor.EntryNames is { } names ? new HashSet<string>(names, StringComparer.Ordinal) : null;
    private int _failedInARow;

    public JournalConsumerDescriptor Descriptor => descriptor;
    public WatchedJournal Journal => journal;

    /// <summary>The slices this worker has.</summary>
    public WatchedSlice?[] Slices { get; } = new WatchedSlice?[JournalHash.Slices];

    public int? Revision { get; set; }

    /// <summary>Whether it is paused or lost entries; a run looks between two calls.</summary>
    public volatile bool Stopped;

    /// <summary>How many entries of it failed alone here, one after the other.</summary>
    public int FailedInARow => Volatile.Read(ref _failedInARow);

    public int Failed() {
        return Interlocked.Increment(ref _failedInARow);
    }

    public void Succeeded() {
        Volatile.Write(ref _failedInARow, 0);
    }

    public bool Takes(EntryRow entry) {
        return _names is null || _names.Contains(entry.Name);
    }
}

/// <summary>
/// A slice of a consumer that this worker has. The worker's loop has it while it is idle, and its run while it is
/// <see cref="Busy"/>.
/// </summary>
internal sealed class WatchedSlice(WatchedConsumer consumer, SliceRow row, WorkerLease lease) {
    public WatchedConsumer Consumer => consumer;

    /// <summary>
    /// The registration that has the slice in the database. The node may have started anew since, and a call under the new one could not
    /// move the position.
    /// </summary>
    public WorkerLease Lease => lease;

    public short No { get; } = row.Slice;
    public int Version { get; } = row.Version;

    /// <summary>The position as the database has it.</summary>
    public long Position { get; set; } = row.Position;

    /// <summary>Up to where the slice has no entry that is not done; written now and then when it is ahead of the position.</summary>
    public long Seen { get; set; } = row.Position;

    public bool HasFailed { get; set; } = row.HasFailed;

    /// <summary>The keys of the entries its run reads that have one in the private queue.</summary>
    public HashSet<string> FailedKeys { get; set; } = [];

    public int Careful { get; set; } = row.Careful;
    public long? Trying { get; set; } = row.Trying;
    public int Losses { get; set; } = row.Losses;
    public DateTimeOffset? HeldUntil { get; set; } = row.HeldUntil;

    public volatile bool Busy;

    /// <summary>Set when it is another node's now, or someone changed it: its run ends after the call.</summary>
    public volatile bool LetGo;
}

/// <summary>The entries of one tenant that one call moves the position over.</summary>
/// <param name="Handled">What the handler gets.</param>
/// <param name="All">These and the ones behind a failed entry of their key, in order.</param>
/// <param name="To">The position after them.</param>
internal sealed record EntryCall(IReadOnlyList<EntryRow> Handled, IReadOnlyList<EntryRow> All, long To);

/// <summary>The slice belongs to another worker, or its position was set: the handler's transaction rolls back.</summary>
internal sealed class SliceTakenOverException() : Exception("The entries belong to another worker, or the consumer's position was set.");
