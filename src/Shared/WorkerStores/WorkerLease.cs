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

    private readonly CancellationTokenSource _lost = new();

    public Guid Id { get; } = Guid.CreateVersion7();
    public CancellationToken Lost => _lost.Token;

    /// <summary>
    /// Counts a renewal for <paramref name="duration"/> from before the statement that wrote it, <paramref name="elapsed"/>
    /// ago, so it ends here before it ends in the database.
    /// </summary>
    public void Renewed(TimeSpan duration, TimeSpan elapsed) {
        if (!expires || _lost.IsCancellationRequested) return;

        var left = duration * Usable - elapsed;
        _lost.CancelAfter(left > TimeSpan.Zero ? left : TimeSpan.Zero);
    }

    public void Lose() {
        _lost.Cancel();
    }

    public void Dispose() {
        _lost.Dispose();
    }
}
