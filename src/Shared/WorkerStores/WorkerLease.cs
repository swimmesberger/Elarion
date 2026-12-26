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
    private readonly CancellationTokenSource _lost = new();

    public Guid Id { get; } = Guid.CreateVersion7();
    public CancellationToken Lost => _lost.Token;

    // Counted from before the statement that renewed it, so it ends here before it ends in the database.
    public void Renewed(TimeSpan leftOver) {
        if (expires && !_lost.IsCancellationRequested) _lost.CancelAfter(leftOver > TimeSpan.Zero ? leftOver : TimeSpan.Zero);
    }

    public void Lose() {
        _lost.Cancel();
    }

    public void Dispose() {
        _lost.Dispose();
    }
}
