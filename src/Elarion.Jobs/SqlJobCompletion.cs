using Elarion.Sql;

namespace Elarion.Jobs;

/// <summary>
/// Marks a run's job done in its handler's own transaction (ADR-0221): one update of the job's row on the scope's SQL
/// session, which the transaction of the handler holds, guarded by the job's id, its worker and its attempt. The job's
/// database work and its end therefore commit together, and a run that was taken over rolls back.
/// </summary>
internal sealed class SqlJobCompletion(
    ISqlSession session, JobTables tables, Guid jobId, Guid workerId, int attempt, TimeProvider time) : IJobCompletion {
    /// <inheritdoc />
    public async ValueTask<bool> CompleteAsync(CancellationToken ct) {
        return await JobStatements.SucceedAsync(session, tables, jobId, workerId, attempt, time.GetUtcNow(), ct)
            .ConfigureAwait(false);
    }
}
