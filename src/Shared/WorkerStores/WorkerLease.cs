using System.Diagnostics;

namespace Elarion.WorkerStores;

/// <summary>
/// One registration of this node in a store. Its token ends when the registration may have been given up: another node took
/// it over, or it was not renewed in time.
/// </summary>
/// <param name="expires">
/// Whether it ends by itself when it is not renewed in time. Not on SQLite: there only a node that writes can take it over,
/// and one that cannot renew because another transaction keeps the file busy would otherwise stop its own runs.
/// </param>
internal sealed class WorkerLease(bool expires) : IDisposable {
    // The part of a lease its runs may use. The rest is for the timer and the runs to notice, which a busy process does late,
    // because another node may take them over the moment the lease ends in the database.
    private const double Usable = 0.9;
    // The part after which a worker with nothing in hand renews it. A run that begins then still has a fifth of it before it stops.
    private const double Renewable = 0.7;

    private readonly CancellationTokenSource _lost = new();
    // The last renewal: when it was asked for, and for how long. The setting may have changed since.
    private long _askedAt;
    private TimeSpan _duration;

    public Guid Id { get; } = Guid.CreateVersion7();
    public CancellationToken Lost => _lost.Token;

    /// <summary>
    /// Counts a renewal for <paramref name="duration"/> from <paramref name="asked"/>, a timestamp from before the statement that
    /// wrote it, so it ends here before it ends in the database.
    /// </summary>
    public void Renewed(TimeSpan duration, long asked) {
        (_askedAt, _duration) = (asked, duration);
        if (!expires || _lost.IsCancellationRequested) return;

        var left = duration * Usable - Stopwatch.GetElapsedTime(asked);
        _lost.CancelAfter(left > TimeSpan.Zero ? left : TimeSpan.Zero);
    }

    /// <summary>
    /// Whether a worker with nothing in hand may leave the renewal to its next round, which comes in <paramref name="next"/>. Only
    /// for the loop that renews it.
    /// </summary>
    public bool CanWait(TimeSpan next) {
        return !_lost.IsCancellationRequested && Stopwatch.GetElapsedTime(_askedAt) + next < _duration * Renewable;
    }

    public void Lose() {
        _lost.Cancel();
    }

    public void Dispose() {
        _lost.Dispose();
    }
}
