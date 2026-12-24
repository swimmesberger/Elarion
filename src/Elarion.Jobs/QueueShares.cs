namespace Elarion.Jobs;

/// <summary>What a claim knows of a queue before it reads it: how many of its jobs the node may start, and its rank.</summary>
/// <param name="Queue">The queue's name.</param>
/// <param name="Room">How many of its jobs this node may start now, given every limit of the node; none below 1.</param>
/// <param name="Priority">Its priority: a queue of a higher one is served first (spec 0084).</param>
/// <param name="Weight">Its weight among the queues of its priority (spec 0093).</param>
internal readonly record struct QueueRoom(
    string Queue, int Room, int Priority = 0, int Weight = JobQueueOptions.DefaultWeight);

/// <summary>What a node may start at one moment, given its limits and what it runs.</summary>
/// <param name="Queues">
/// Its queues with their room, priority and weight. One without room stays in the list, so that its turns pass while it is
/// at its limit.
/// </param>
/// <param name="Places">How many jobs it may start, across <paramref name="Queues"/>.</param>
internal sealed record NodeRoom(IReadOnlyList<QueueRoom> Queues, int Places) {
    /// <summary>
    /// The queue of the deliveries of events with its own room, which takes none of <see cref="Places"/> and no turn of the
    /// other queues (spec 0104, FR-005); <see langword="null"/> when no event has a consumer.
    /// </summary>
    public QueueRoom? Events { get; init; }

    /// <summary>How many jobs of <paramref name="queue"/> the node may start when it starts no other.</summary>
    public int RoomOf(string queue) {
        if (Events is { } events && events.Queue == queue) return events.Room;

        return Math.Min(Places, Queues.FirstOrDefault(candidate => candidate.Queue == queue).Room);
    }
}

/// <summary>
/// How the queues of one store share the jobs this node starts there (ADR-0253): by priority, and among the queues of one
/// priority in proportion to their weights, by stride scheduling.
/// </summary>
/// <remarks>
/// <para>
/// Each queue has a pass, the point at which its next start comes, and a stride, one divided by its weight. The queue of
/// the lowest pass gets the next free place, and its pass moves on by its stride. With the weights 1, 3 and 8 any twelve
/// starts in a row hold 1, 3 and 8 while all three have work. Of two queues at one pass the one that had work when it was
/// last asked goes first, then the heavier, then the name that sorts first.
/// </para>
/// <para>
/// A pass is kept as its distance from the present, which is the pass of the last start of its priority. So the numbers
/// stay small, no clock is kept, and a queue whose priority changes brings its pass along. The
/// passes are this node's and live in memory: a restart forgets them, which costs at most one round of the weights.
/// </para>
/// </remarks>
internal sealed class QueueShares {
    // Far below the smallest stride (1 / 1000): passes this close are a tie, which the weight and the name decide and
    // rounding must not.
    private const double Tie = 1e-9;

    private readonly Dictionary<string, (double Pass, bool HadWork)> _queues = new(StringComparer.Ordinal);

    /// <summary>
    /// The turns of one claim over <paramref name="rooms"/>. They change nothing here until <see cref="Keep"/>, since a claim
    /// that rolls back started nothing.
    /// </summary>
    public Turns Begin(IReadOnlyList<QueueRoom> rooms) {
        return new Turns(rooms, _queues);
    }

    /// <summary>Keeps what the queues of <paramref name="turns"/> started, once their claim committed.</summary>
    public void Keep(Turns turns) {
        foreach (var (queue, pass, hadWork) in turns.Outcome()) _queues[queue] = (pass, hadWork);
    }

    /// <summary>The turns of one claim: whose the next free place is, until no queue may start another job.</summary>
    internal sealed class Turns {
        private readonly Entry[] _entries;
        // The priorities' presents, each on a scale of its own, from zero at the start of the claim.
        private readonly Dictionary<int, double> _present = [];

        internal Turns(IReadOnlyList<QueueRoom> rooms, Dictionary<string, (double Pass, bool HadWork)> queues) {
            _entries = new Entry[rooms.Count];
            for (var index = 0; index < rooms.Count; index++) {
                var room = rooms[index];
                var stride = 1d / room.Weight;
                // A queue that had work is never more than a stride away: one whose weight was raised must not wait out its
                // former stride. One seen for the first time is taken to have work.
                _entries[index] = !queues.TryGetValue(room.Queue, out var queue) ? new Entry(room, stride, stride, true)
                    : queue.HadWork ? new Entry(room, stride, Math.Min(queue.Pass, stride), true)
                    : new Entry(room, stride, queue.Pass, false);
                _present[room.Priority] = 0;
            }
        }

        /// <summary>
        /// The queue the next free place belongs to; <see langword="null"/> when none is left. Answer it with
        /// <see cref="Started"/> or <see cref="PassOver"/> before asking again.
        /// </summary>
        public QueueRoom? Next() {
            Entry? next = null;
            foreach (var entry in _entries)
                if (!entry.IsOut && (next is null || Before(entry, next)))
                    next = entry;

            return next?.Room;
        }

        /// <summary>The queue started a job in the place.</summary>
        public void Started(string queue) {
            var entry = Find(queue);
            _present[entry.Room.Priority] = entry.Pass;
            entry.Pass += entry.Stride;
            entry.HadWork = true;
        }

        /// <summary>
        /// The queue could not take the place, because it has no due job, is paused or held, or reached a limit. It is out for the
        /// rest of the claim, and saves nothing up for later (see <see cref="Outcome"/>).
        /// </summary>
        public void PassOver(string queue) {
            var entry = Find(queue);
            entry.IsOut = true;
            entry.HadWork = false;
        }

        /// <summary>
        /// Each queue's pass after the claim, as its distance from the present of its priority, and whether it had work when
        /// it was last asked.
        /// </summary>
        /// <remarks>
        /// A queue that was passed over comes again one stride from the present, but not before the next queue of its
        /// priority that had work: that one starts a job first, and the passed-over queue has the turn after it. Otherwise a
        /// heavy queue without work would be read before every single start of a light one. That wait is cut at every claim
        /// to what it would be now, so a queue passed over beside a light one does not wait as long once a heavy one starts.
        /// </remarks>
        internal IEnumerable<(string Queue, double Pass, bool HadWork)> Outcome() {
            foreach (var entry in _entries) {
                if (entry.HadWork) {
                    yield return (entry.Room.Queue, Distance(entry), true);
                    continue;
                }

                var comesAgain = Math.Max(entry.Stride, NextWithWork(entry.Room.Priority));
                yield return (entry.Room.Queue, entry.IsOut ? comesAgain : Math.Min(Distance(entry), comesAgain), false);
            }
        }

        // The distance to the next turn of a queue of the priority that had work, or 0 when none had.
        private double NextWithWork(int priority) {
            var next = double.PositiveInfinity;
            foreach (var entry in _entries)
                if (entry.HadWork && entry.Room.Priority == priority) next = Math.Min(next, Distance(entry));

            return double.IsPositiveInfinity(next) ? 0 : next;
        }

        private double Distance(Entry entry) {
            return Math.Max(0, entry.Pass - _present[entry.Room.Priority]);
        }

        private static bool Before(Entry entry, Entry other) {
            if (entry.Room.Priority != other.Room.Priority) return entry.Room.Priority > other.Room.Priority;
            if (Math.Abs(entry.Pass - other.Pass) > Tie) return entry.Pass < other.Pass;
            if (entry.HadWork != other.HadWork) return entry.HadWork;
            if (entry.Room.Weight != other.Room.Weight) return entry.Room.Weight > other.Room.Weight;

            return string.CompareOrdinal(entry.Room.Queue, other.Room.Queue) < 0;
        }

        private Entry Find(string queue) {
            return Array.Find(_entries, entry => entry.Room.Queue == queue)
                   ?? throw new InvalidOperationException($"The claim has no queue '{queue}'.");
        }

        private sealed class Entry(QueueRoom room, double stride, double pass, bool hadWork) {
            public QueueRoom Room { get; } = room;
            public double Stride { get; } = stride;
            public double Pass { get; set; } = pass;
            public bool HadWork { get; set; } = hadWork;
            public bool IsOut { get; set; }
        }
    }
}
