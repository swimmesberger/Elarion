using Elarion.Sql;
using Elarion.Sql.Stores;

namespace Elarion.Jobs;

/// <summary>
/// A wait of the job store (spec 0083, FR-022): the job waits until <see cref="JobWait.Until"/>, unless what it waits for
/// happened before its end committed, which the worker asks in the transaction that writes the end.
/// </summary>
/// <remarks>
/// <para>
/// The event that ends the wait makes a waiting job due in its own transaction, and finds nothing to do while the job is
/// still running. <see cref="IsOverAsync"/> closes that gap: it takes a lock the event's transaction takes as well, before
/// it reads, so the event either committed before the read, which sees it, or waits for the end's commit and then finds
/// the job waiting. A wake-up is never lost between an advance's last read and its end.
/// </para>
/// <para>
/// Derive a wait for each kind of event; a wait for a time alone is a plain <see cref="JobWait"/>.
/// </para>
/// </remarks>
/// <param name="until">When the job is due again by itself.</param>
internal abstract class SqlJobWait(DateTimeOffset until) : JobWait(until) {
    /// <summary>
    /// Whether what the job waits for already happened, asked in the end's transaction <paramref name="tx"/> before the
    /// end is written: then the job is due at once.
    /// </summary>
    /// <param name="tx">The worker's transaction that writes the end.</param>
    /// <param name="tables">The job store's tables.</param>
    /// <param name="provider">The store's database.</param>
    /// <param name="jobId">The job that waits.</param>
    /// <param name="ct">Cancels the read.</param>
    public abstract Task<bool> IsOverAsync(ISqlStatementSession tx, JobTables tables, StoreProvider provider, Guid jobId,
        CancellationToken ct);
}

/// <summary>
/// A wait for another job's end (spec 0083, FR-012): a workflow run whose step runs as that job. Not due by itself; the
/// end of the other job makes it due (<c>tr_elarion_jobs_wake_parent</c>).
/// </summary>
/// <param name="awaited">The job the run waits for.</param>
internal sealed class JobEndWait(Guid awaited) : SqlJobWait(JobStatements.NotDue) {
    /// <summary>The job the run waits for.</summary>
    public Guid Awaited { get; } = awaited;

    /// <inheritdoc />
    /// <remarks>
    /// The awaited job's row is locked first (a share lock on PostgreSQL, the one writer on SQLite), so its end either
    /// committed before this read, which sees it, or waits for this transaction, and its wake-up then finds the run
    /// waiting. A job that is gone has ended too.
    /// </remarks>
    public override async Task<bool> IsOverAsync(ISqlStatementSession tx, JobTables tables, StoreProvider provider,
        Guid jobId, CancellationToken ct) {
        var state = await tx.QueryValueOrDefaultAsync<string?>(
                $"SELECT state FROM {tables.Jobs} WHERE id = {Awaited}{JobStatements.ForShare(provider)}", ct)
            .ConfigureAwait(false);
        return state is not (JobStates.Waiting or JobStates.Running);
    }
}
