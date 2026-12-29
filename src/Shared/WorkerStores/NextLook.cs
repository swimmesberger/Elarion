using System.Diagnostics;

namespace Elarion.WorkerStores;

/// <summary>
/// When a worker that rests looks into its store although nothing told it to (ADR-0322): at the time of what it knows to come,
/// and after <paramref name="atLeastEvery"/> all the same, because there may be something nobody told it of.
/// </summary>
/// <param name="time">The clock the times of the rows are compared with.</param>
/// <param name="atLeastEvery">The longest time between two looks, on the system's clock.</param>
internal sealed class NextLook(TimeProvider time, Func<TimeSpan> atLeastEvery) {
    private readonly Lock _lock = new();
    private DateTimeOffset _at = DateTimeOffset.MinValue;
    private long _lookedAt;

    /// <summary>Whether to look now.</summary>
    public bool IsTime {
        get {
            lock (_lock) return _at <= time.GetUtcNow() || Stopwatch.GetElapsedTime(_lookedAt) >= atLeastEvery();
        }
    }

    /// <summary>
    /// A look begins, and what it finds is added with <see cref="At"/>. What comes meanwhile stays for the next one, because this
    /// one may not see it.
    /// </summary>
    public void Begin() {
        lock (_lock) (_at, _lookedAt) = (DateTimeOffset.MaxValue, Stopwatch.GetTimestamp());
    }

    /// <summary>There is something to do at <paramref name="at"/>.</summary>
    public void At(DateTimeOffset at) {
        lock (_lock)
            if (at < _at) _at = at;
    }

    /// <summary>The next round looks: the last look failed, or something may have been missed.</summary>
    public void Now() {
        At(DateTimeOffset.MinValue);
    }
}
