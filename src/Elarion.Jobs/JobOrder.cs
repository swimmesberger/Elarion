using System.Data;
using System.Data.Common;
using Elarion.Sql;
using Elarion.Sql.Stores;

namespace Elarion.Jobs;

/// <summary>
/// The order of the jobs of a key (spec 0104, <see cref="Abstractions.Jobs.JobKeyAttribute.InOrder"/>) beyond what the
/// triggers of the job table do (<see cref="Migrations.JobOrderMigration"/>): which transactions they cannot see all of,
/// and the repair that makes up for it.
/// </summary>
/// <remarks>
/// A transaction above read committed reads one snapshot, so what another transaction of the key committed since is
/// hidden from the triggers that fire in it. An enqueue there is always blocked, and an end there may leave the job
/// behind it blocked. Neither breaks the order: what is lost is only that somebody makes the first job of the key due.
/// The worker does, at once when it knows of such a transaction on its node, and by its interval otherwise.
/// </remarks>
internal static class JobOrder {
    /// <summary>A job's <see cref="JobRow.OrderNo"/> as a statement writes it to ask for a place; the trigger gives one.</summary>
    public const long AskForPlace = 0;

    /// <summary>Whether what a trigger reads in <paramref name="transaction"/> can be older than the key's lock.</summary>
    public static bool MayMiss(StoreProvider provider, DbTransaction? transaction) {
        return provider == StoreProvider.PostgreSql && transaction is not null
               && transaction.IsolationLevel is not (IsolationLevel.ReadCommitted or IsolationLevel.ReadUncommitted
                   or IsolationLevel.Unspecified);
    }

    /// <summary>
    /// Makes the first job of every key due that is blocked although no job is before it, and answers how many there were.
    /// </summary>
    /// <remarks>
    /// It needs no lock of a key: a number is given under it, so once a job is visible no lower number of its key appears,
    /// and the first one stays the first until it ends. The walk visits each key with a place once, over the partial index
    /// of the places, whatever else the table holds. A row that is locked is being cancelled; its end frees the next one.
    /// </remarks>
    public static Task<int> FreeBlockedAsync(ISqlStatementSession session, StoreProvider provider, JobTables tables,
        CancellationToken ct) {
        return session.ExecuteAsync(
            $"""
             WITH RECURSIVE ordered(k) AS (
                 SELECT min(job_key) FROM {tables.Jobs} WHERE order_no > 0
                 UNION ALL
                 SELECT (SELECT min(j.job_key) FROM {tables.Jobs} j WHERE j.order_no > 0 AND j.job_key > ordered.k)
                 FROM ordered WHERE ordered.k IS NOT NULL)
             UPDATE {tables.Jobs} SET due_on_utc = blocked_due_on_utc, blocked_due_on_utc = NULL
             WHERE blocked_due_on_utc IS NOT NULL AND id IN (
                 SELECT b.id FROM {tables.Jobs} b
                 WHERE b.blocked_due_on_utc IS NOT NULL AND b.id IN (
                     SELECT (SELECT f.id FROM {tables.Jobs} f WHERE f.job_key = ordered.k AND f.order_no > 0
                             ORDER BY f.order_no LIMIT 1)
                     FROM ordered WHERE ordered.k IS NOT NULL){JobStatements.ForUpdate(provider, skipLocked: true)})
             """, ct);
    }
}
