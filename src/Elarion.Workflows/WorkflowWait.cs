// ELMOD035: the statements join the Jobs module's own jobs table, which JobTables picks at run time from its two sets.
#pragma warning disable ELMOD035

using Elarion.Jobs;
using Elarion.Sql;
using Elarion.Sql.Stores;

namespace Elarion.Workflows;

/// <summary>
/// Every wait of a workflow run (spec 0083, FR-022, FR-028): what the run waits for, a step's job, a signal or a time,
/// and a cancel. The run is due at once when what it waits for already happened, or when it was cancelled, or cancelled
/// otherwise, after the advance read its row.
/// </summary>
/// <remarks>
/// A cancel locks the run's job row before it writes its choice to the run's row (<see cref="SqlWorkflows"/>). The end of
/// an advance that waits locks the same row, after the lock its own kind of wait takes, and reads the choice: a cancel
/// that committed first is seen here, and one that commits later waits for the end and then finds the run waiting. The
/// choice the advance ran under is not news: a run that runs its undos and waits for a step's job to stop would otherwise
/// be due again at every end.
/// </remarks>
/// <param name="inner">What the run waits for.</param>
/// <param name="runId">The run.</param>
/// <param name="knownCancel">The cancel the advance ran under (<see cref="WorkflowCancelModes"/>), or none.</param>
internal sealed class WorkflowWait(JobWait inner, Guid runId, string? knownCancel) : SqlJobWait(inner.Until) {
    /// <summary>What the run waits for.</summary>
    public JobWait Inner { get; } = inner;

    /// <inheritdoc />
    public override async Task<bool> IsOverAsync(ISqlStatementSession tx, JobTables tables, StoreProvider provider,
        Guid jobId, CancellationToken ct) {
        if (Inner is SqlJobWait own && await own.IsOverAsync(tx, tables, provider, jobId, ct).ConfigureAwait(false))
            return true;

        // A signal's wait locked the row already; the others lock it here.
        if (Inner is not SignalWait)
            await tx.QueryValueOrDefaultAsync<Guid?>(
                    $"SELECT id FROM {tables.Jobs} WHERE id = {jobId}{JobStatements.ForUpdate(provider)}", ct)
                .ConfigureAwait(false);
        var cancel = await tx.QueryValueOrDefaultAsync<string?>(
                $"SELECT cancel_mode FROM elarion_workflow_runs WHERE id = {runId}", ct)
            .ConfigureAwait(false);
        return !string.Equals(cancel, knownCancel, StringComparison.Ordinal);
    }
}
