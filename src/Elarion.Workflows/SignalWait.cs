// ELMOD035: the statements join the Jobs module's own jobs table, which JobTables picks at run time from its two sets.
#pragma warning disable ELMOD035

using Elarion.Jobs;
using Elarion.Sql;
using Elarion.Sql.Stores;

namespace Elarion.Workflows;

/// <summary>
/// A run that waits for a signal (spec 0083, FR-018, FR-020): due at the wait's deadline, or at once when a signal of its
/// name arrived before the advance's end committed.
/// </summary>
/// <remarks>
/// A signal makes a waiting run due in the transaction that sends it, after it locked the run's job row
/// (<see cref="SqlWorkflows"/>). A signal sent while the advance runs finds the run running and cannot do so; the end
/// closes that gap: it locks the same row before it looks for a signal (an update lock on PostgreSQL, the one writer on
/// SQLite), so a signal that committed first is seen here, and one that commits later waits for the end and then finds the
/// run waiting. A signal is never lost between the advance's last look and its end.
/// </remarks>
/// <param name="until">The wait's deadline.</param>
/// <param name="runId">The run.</param>
/// <param name="signal">The signal's name.</param>
internal sealed class SignalWait(DateTimeOffset until, Guid runId, string signal) : SqlJobWait(until) {
    /// <inheritdoc />
    public override async Task<bool> IsOverAsync(ISqlStatementSession tx, JobTables tables, StoreProvider provider,
        Guid jobId, CancellationToken ct) {
        await tx.QueryValueOrDefaultAsync<Guid?>(
                $"SELECT id FROM {tables.Jobs} WHERE id = {jobId}{JobStatements.ForUpdate(provider)}", ct)
            .ConfigureAwait(false);
        var sent = await tx.QueryValueOrDefaultAsync<long?>(
                $"SELECT id FROM elarion_workflow_signals WHERE run_id = {runId} AND name = {signal} LIMIT 1", ct)
            .ConfigureAwait(false);
        return sent is not null;
    }
}
