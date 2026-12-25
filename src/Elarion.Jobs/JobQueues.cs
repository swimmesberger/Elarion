using Elarion.Abstractions;
using Elarion.Abstractions.Jobs;
using Elarion.Abstractions.MultiTenancy;
using Elarion.AmbientTenant;
using Elarion.Jobs.Operations;
using Elarion.Sql;
using Elarion.Sql.Stores;
using Microsoft.Extensions.Options;

namespace Elarion.Jobs;

/// <summary>
/// The queues of the store the caller works on (spec 0082, FR-013 to FR-015): each with its waiting and running jobs, its
/// oldest overdue job, its limits, its priority and its pause; and the pause and the resume of a queue. The store is the one
/// <see cref="IJobs"/> works on for the caller (<see cref="JobStores.OpenForCaller"/>).
/// </summary>
/// <remarks>
/// <para>
/// A pause is a row of the store's <see cref="JobTables.QueuePauses"/>. The claim reads it in the statement that looks for
/// a queue's due jobs (<c>NOT EXISTS</c> on its primary key), so a claim sends no statement more for it, paused queue or
/// not. A pause takes the claim's lock on PostgreSQL before it writes, as every claim does, so it commits between two
/// claims: once it answers, no node starts a job of the queue, and a claim that was under way when it was called started
/// what it had already found. On SQLite the claim holds the write lock, which the pause's write waits for alike.
/// </para>
/// <para>
/// A hold (spec 0092) is what a job puts on its own queue with <see cref="AppError.RetryAfter"/>: a row of
/// <see cref="JobTables.QueueHolds"/>, written with the end of the job's attempt under the same lock and read by the claim
/// in the same statement. It ends by its time, or by a resume, which ends a pause and a hold alike.
/// </para>
/// <para>
/// A pause is per store, as a schedule's pause is: under a store per tenant a tenant's store and the tenant catalog each
/// have their own; in a store that several tenants share, a queue holds the jobs of every tenant, so only a caller in no
/// tenant or in the system scope pauses or resumes it (<see cref="CrossesTenants"/>).
/// </para>
/// </remarks>
internal sealed class JobQueues(
    ISqlSession session,
    ISqlDatabase database,
    JobCatalog catalog,
    IOptionsMonitor<JobsOptions> options,
    TimeProvider time,
    JobHints hints,
    IServiceProvider services) {
    private static readonly string[] Active = [JobStates.Waiting, JobStates.Running];

    // The states jobs status counts per queue: the work that waits or runs, and the work that ended and wants an operator.
    private static readonly string[] Counted = [JobStates.Waiting, JobStates.Running, JobStates.Failed, JobStates.Interrupted];

    /// <summary>
    /// Whether a pause or a resume in the caller's scope would stop or start the jobs of other tenants
    /// (<see cref="JobStores.CrossesTenants"/>).
    /// </summary>
    public bool CrossesTenants => JobStores.CrossesTenants(services);

    /// <summary>
    /// Every queue a job of the build kept in the caller's store declares, a waiting or running job of the store is in, or a
    /// pause or a hold of the store names, by name; with <paramref name="only"/> that queue alone, known or not.
    /// </summary>
    public async Task<IReadOnlyList<QueueInfo>> ListAsync(string? only, CancellationToken ct) {
        await using var store = JobStores.OpenForCaller(services, session, database);
        // The counts are the caller's jobs (FR-012); a pause is the store's.
        var queues = await ReadAsync(store, catalog, services, TenantLabel.Read(services), only, ended: false,
                time.GetUtcNow(), ct)
            .ConfigureAwait(false);
        var limits = options.CurrentValue.Queues;
        var infos = new List<QueueInfo>(queues.Count);
        foreach (var queue in queues) {
            limits.TryGetValue(queue.Name, out var limit);
            infos.Add(new QueueInfo {
                Name = queue.Name,
                Waiting = (int)queue.Count.Waiting,
                Running = (int)queue.Count.Running,
                OldestOverdueAt = queue.Count.OldestOverdue,
                PerNode = options.CurrentValue.PerNodeOf(queue.Name),
                AcrossNodes = limit?.AcrossNodes,
                Priority = limit?.Priority ?? 0,
                Weight = limit?.Weight ?? JobQueueOptions.DefaultWeight,
                PausedAt = queue.Pause?.PausedOnUtc,
                PauseNote = queue.Pause?.PauseNote,
                HeldUntil = queue.Hold?.HeldUntil,
                HoldReason = queue.Hold?.Reason
            });
        }

        return infos;
    }

    /// <summary>
    /// The queues of <paramref name="store"/> by name, each with its counts, its pause and its hold: every queue a job of
    /// the build kept in that kind of store declares (spec 0084, FR-008), a counted job is in, or a pause or a hold names;
    /// with <paramref name="only"/> that queue alone. The list of the queue operations and <c>jobs status</c> read them alike (spec 0082, FR-013, FR-017).
    /// </summary>
    /// <param name="store">The store.</param>
    /// <param name="catalog">The jobs of the build.</param>
    /// <param name="services">The services of the scope the store was opened in, which say what kind of store it is.</param>
    /// <param name="tenant">The label the counts are limited to; <see langword="null"/> counts every job of the store.</param>
    /// <param name="only">The one queue to read, or <see langword="null"/> for every one.</param>
    /// <param name="ended">
    /// Whether the failed and interrupted jobs are counted too. Without them the statement visits only the waiting and
    /// running rows; with them also the failed and interrupted ones, never the succeeded or cancelled ones, which the
    /// retention keeps by the thousand: <c>state IN (…)</c> is served by the index <c>(state, id)</c>.
    /// </param>
    /// <param name="now">The time a waiting job is overdue by.</param>
    /// <param name="ct">Cancels the reads.</param>
    /// <remarks>Three statements: the counts by queue, grouped in the database, the pauses and the holds.</remarks>
    internal static async Task<IReadOnlyList<QueueState>> ReadAsync(JobStoreCall store, JobCatalog catalog,
        IServiceProvider services, string? tenant, string? only, bool ended, DateTimeOffset now, CancellationToken ct) {
        var one = only is null ? SqlStatement.Empty : new SqlStatement($" AND queue = {only}");
        var counts = await store.Session.QueryAsync<QueueCount>(
                $"""
                 SELECT queue,
                        sum(CASE WHEN state = {JobStates.Waiting} THEN 1 ELSE 0 END) AS waiting,
                        sum(CASE WHEN state = {JobStates.Running} THEN 1 ELSE 0 END) AS running,
                        sum(CASE WHEN state = {JobStates.Failed} THEN 1 ELSE 0 END) AS failed,
                        sum(CASE WHEN state = {JobStates.Interrupted} THEN 1 ELSE 0 END) AS interrupted,
                        min(CASE WHEN state = {JobStates.Waiting} AND due_on_utc <= {now} THEN due_on_utc END) AS oldest_overdue
                 FROM {store.Tables.Jobs}
                 WHERE state IN {(ended ? Counted : Active)}{TenantLabel.Matches(tenant)}{one}
                 GROUP BY queue
                 """,
                ct)
            .ConfigureAwait(false);
        var pauses = await store.Session.QueryAsync<QueuePause>(
                $"SELECT queue, paused_on_utc, pause_note FROM {store.Tables.QueuePauses} WHERE 1 = 1{one}", ct)
            .ConfigureAwait(false);

        // Spec 0092: only the holds that have not ended; the row of one that has waits for the purge.
        var holds = await store.Session.QueryAsync<QueueHold>(
                $"SELECT queue, held_until, reason FROM {store.Tables.QueueHolds} WHERE held_until > {now}{one}", ct)
            .ConfigureAwait(false);

        var names = new SortedSet<string>(StringComparer.Ordinal);
        if (only is not null) {
            names.Add(only);
        }
        else {
            var ownStore = JobStores.ReadsOwnStore(services);
            var apart = services.GetService(typeof(IStoreLoop)) is not null;
            foreach (var job in catalog.All)
                if (JobStores.BelongsIn(job, ownStore, apart))
                    names.UnionWith(DeclaredQueues.Of(job));
            foreach (var count in counts) names.Add(count.Queue);
            foreach (var pause in pauses) names.Add(pause.Queue);
            foreach (var hold in holds) names.Add(hold.Queue);
        }

        var byQueue = counts.ToDictionary(static count => count.Queue, StringComparer.Ordinal);
        var pausedBy = pauses.ToDictionary(static pause => pause.Queue, StringComparer.Ordinal);
        var heldBy = holds.ToDictionary(static hold => hold.Queue, StringComparer.Ordinal);
        var queues = new List<QueueState>(names.Count);
        foreach (var name in names) {
            var count = byQueue.GetValueOrDefault(name)
                        ?? new QueueCount { Queue = name, Waiting = 0, Running = 0, Failed = 0, Interrupted = 0 };
            queues.Add(new QueueState(name, count, pausedBy.GetValueOrDefault(name),
                heldBy.GetValueOrDefault(name)));
        }

        return queues;
    }

    /// <summary>
    /// Pauses <paramref name="queue"/> in the caller's store with <paramref name="note"/>: a paused queue keeps the time
    /// of its first pause and takes the new note. Commits before it returns, in a transaction of its own unless the
    /// session has one open, which then holds the claim's lock until it ends.
    /// </summary>
    public async Task PauseAsync(string queue, string? note, CancellationToken ct) {
        var now = time.GetUtcNow();
        await using var store = JobStores.OpenForCaller(services, session, database);
        var provider = await JobStatements.ProviderOfAsync(store.Session, ct).ConfigureAwait(false);
        if (store.Session.CurrentTransaction is not null) {
            await WriteAsync(store.Session).ConfigureAwait(false);
            return;
        }

        await using var transaction = await store.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
        await WriteAsync(transaction).ConfigureAwait(false);
        await transaction.CommitAsync(ct).ConfigureAwait(false);

        async Task WriteAsync(ISqlStatementSession on) {
            // Between two claims: a claim that runs now has read the pauses already, and the next one reads this one.
            await JobStatements.TakeClaimLockAsync(on, provider, store.Tables, ct).ConfigureAwait(false);

            await on.ExecuteAsync(
                    $"""
                     INSERT INTO {store.Tables.QueuePauses} (queue, paused_on_utc, pause_note)
                     VALUES ({queue}, {now}, {note})
                     ON CONFLICT (queue) DO UPDATE SET pause_note = excluded.pause_note
                     """,
                    ct)
                .ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Resumes <paramref name="queue"/> in the caller's store, ending its pause and its hold (spec 0092), and wakes the
    /// workers of this node and, where hints are on, of the other nodes for it, so its due jobs start without waiting for a
    /// poll. A queue that is neither paused nor held stays as it is and wakes nobody.
    /// </summary>
    public async Task ResumeAsync(string queue, CancellationToken ct) {
        await using var store = JobStores.OpenForCaller(services, session, database);
        int deleted;
        if (store.Session.CurrentTransaction is not null) {
            deleted = await DeleteAsync(store.Session).ConfigureAwait(false);
        }
        else {
            // Together, so no reader finds the queue half resumed.
            await using var transaction = await store.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
            deleted = await DeleteAsync(transaction).ConfigureAwait(false);
            await transaction.CommitAsync(ct).ConfigureAwait(false);
        }

        // Outside a caller's transaction the deletes committed; the module's operations open none.
        if (deleted > 0) hints.Resumed(store.Key, queue);

        async Task<int> DeleteAsync(ISqlStatementSession on) {
            return await on.ExecuteAsync($"DELETE FROM {store.Tables.QueuePauses} WHERE queue = {queue}", ct)
                       .ConfigureAwait(false)
                   + await on.ExecuteAsync($"DELETE FROM {store.Tables.QueueHolds} WHERE queue = {queue}", ct)
                       .ConfigureAwait(false);
        }
    }
}

/// <summary>
/// One queue as <see cref="JobQueues.ReadAsync"/> reads it: its counts, its pause when it is paused, and its hold while it
/// is held.
/// </summary>
internal sealed record QueueState(string Name, QueueCount Count, QueuePause? Pause, QueueHold? Hold);

/// <summary>
/// The waiting, running, failed and interrupted jobs of one queue, and the due time of its oldest overdue one; the failed
/// and interrupted are counted only where the read asks for them.
/// </summary>
[SqlRecord("elarion_jobs")]
internal sealed partial record QueueCount {
    public required string Queue { get; init; }

    public required long Waiting { get; init; }

    public required long Running { get; init; }

    public required long Failed { get; init; }

    public required long Interrupted { get; init; }

    public DateTimeOffset? OldestOverdue { get; init; }
}

/// <summary>A row of <c>elarion_job_queue_pauses</c>: a paused queue, since when, and why.</summary>
[SqlRecord("elarion_job_queue_pauses")]
internal sealed partial record QueuePause {
    [SqlKey]
    public required string Queue { get; init; }

    public required DateTimeOffset PausedOnUtc { get; init; }

    public string? PauseNote { get; init; }
}

/// <summary>A row of <c>elarion_job_queue_holds</c> (spec 0092): a queue a job holds, until when, and what the job said.</summary>
[SqlRecord("elarion_job_queue_holds")]
internal sealed partial record QueueHold {
    [SqlKey]
    public required string Queue { get; init; }

    public required DateTimeOffset HeldUntil { get; init; }

    public string? Reason { get; init; }
}

/// <summary>
/// The queues a job declares (spec 0084): its <see cref="JobDescriptor.Queue"/> and its
/// <see cref="JobDescriptor.OtherQueues"/>. A node serves every queue a job of its build declares.
/// </summary>
internal static class DeclaredQueues {
    /// <summary>The queues <paramref name="job"/> may wait in, its default first.</summary>
    public static IEnumerable<string> Of(JobDescriptor job) {
        return job.OtherQueues.Count == 0 ? [job.Queue] : job.OtherQueues.Prepend(job.Queue);
    }

    /// <summary>Every queue the jobs of <paramref name="jobs"/> declare, once each, in ordinal order.</summary>
    public static string[] All(IEnumerable<JobDescriptor> jobs) {
        return jobs.SelectMany(Of).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
    }

    /// <summary>
    /// The queue an enqueue of <paramref name="job"/> writes: <paramref name="chosen"/> when the job declares it, the job's
    /// default without one (FR-002, FR-003).
    /// </summary>
    /// <exception cref="ArgumentException">The job does not declare <paramref name="chosen"/>.</exception>
    public static string Choose(JobDescriptor job, string? chosen, string parameter) {
        if (chosen is null || string.Equals(chosen, job.Queue, StringComparison.Ordinal)) return job.Queue;

        foreach (var other in job.OtherQueues)
            if (string.Equals(chosen, other, StringComparison.Ordinal))
                return other;

        throw new ArgumentException(
            $"The job '{job.Name}' cannot wait in the queue '{chosen}': it declares the queues "
            + $"{string.Join(", ", Of(job).Select(static queue => $"'{queue}'"))}. Name one of them in JobOptions.Queue, or "
            + "list the queue in the OtherQueues of its [Job].", parameter);
    }
}
