namespace Elarion.Abstractions.Coordination;

/// <summary>
/// Sends hints with the commit of the scope's unit of work (ADR-0300): they exist when, and only when, the outermost transaction
/// commits. For what no poll would find, such as an eviction or a changed setting. Scoped.
/// </summary>
/// <remarks>
/// On PostgreSQL with several nodes the hint is part of the transaction. On one node, under a store per tenant and with a
/// channel that is not the application's database, it follows the commit, and the unit of work ends once it is out.
/// </remarks>
/// <example>
/// <code>
/// await sql.ExecuteAsync($"UPDATE prices SET amount = {amount} WHERE id = {id}", ct);
/// await commitHints.SendAsync("prices", id.ToString(), ct);   // every node hears it, if this commits
/// </code>
/// </example>
public interface ICommitHints {
    /// <summary>
    /// Sends <paramref name="text"/> on <paramref name="channel"/> with the commit. A rollback, also one to a savepoint, takes it
    /// back. Without an open transaction it is sent now. Either way this node has heard it when the unit of work, or this call,
    /// has ended.
    /// </summary>
    ValueTask SendAsync(string channel, string text, CancellationToken cancellationToken = default);

    /// <summary>
    /// Sends <paramref name="text"/> once the transaction has committed, or now without one, and nobody waits for it: the
    /// commit costs nothing more, and the hint may be a moment late.
    /// </summary>
    void SendAfterCommit(string channel, string text);

    /// <summary>
    /// Runs <paramref name="work"/> right before each commit of the scope, in its transaction, until the handle is disposed. For a
    /// command without a unit of work of its own that commits several: what it calls <see cref="SendAsync"/> for goes with
    /// each of them.
    /// </summary>
    IDisposable BeforeEachCommit(Func<CancellationToken, ValueTask> work);
}
