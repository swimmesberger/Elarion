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
/// oldest overdue job, its limits and its pause; and the pause and the resume of a queue. The store is the one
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

    /// <summary>
    /// Whether a pause or a resume in the caller's scope would stop or start the jobs of other tenants
    /// (<see cref="JobStores.CrossesTenants"/>).
    /// </summary>
    public bool CrossesTenants => JobStores.CrossesTenants(services);

    /// <summary>
    /// Every queue a job of the build kept in the caller's store names, a waiting or running job of the store is in, or a
    /// pause of the store names, by name; with <paramref name="only"/> that queue alone, known or not.
    /// </summary>
    public async Task<IReadOnlyList<QueueInfo>> ListAsync(string? only, CancellationToken ct) {
        var tenant = TenantLabel.Read(services);
        var now = time.GetUtcNow();
        await using var store = JobStores.OpenForCaller(services, session, database);
        var one = only is null ? SqlStatement.Empty : new SqlStatement($" AND queue = {only}");
        // The counts are the caller's jobs (FR-012); a pause is the store's.
        var counts = await store.Session.QueryAsync<QueueCount>(
                $"""
                 SELECT queue,
                        sum(CASE WHEN state = {JobStates.Waiting} THEN 1 ELSE 0 END) AS waiting,
                        sum(CASE WHEN state = {JobStates.Running} THEN 1 ELSE 0 END) AS running,
                        min(CASE WHEN state = {JobStates.Waiting} AND due_on_utc <= {now} THEN due_on_utc END) AS oldest_overdue
                 FROM {store.Tables.Jobs}
                 WHERE state IN {Active}{TenantLabel.Matches(tenant)}{one}
                 GROUP BY queue
                 """,
                ct)
            .ConfigureAwait(false);
        var pauses = await store.Session.QueryAsync<QueuePause>(
                $"SELECT queue, paused_on_utc, pause_note FROM {store.Tables.QueuePauses} WHERE 1 = 1{one}", ct)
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
                    names.Add(job.Queue);
            foreach (var count in counts) names.Add(count.Queue);
            foreach (var pause in pauses) names.Add(pause.Queue);
        }

        var byQueue = counts.ToDictionary(static count => count.Queue, StringComparer.Ordinal);
        var pausedBy = pauses.ToDictionary(static pause => pause.Queue, StringComparer.Ordinal);
        var limits = options.CurrentValue.Queues;
        var queues = new List<QueueInfo>(names.Count);
        foreach (var name in names) {
            byQueue.TryGetValue(name, out var count);
            pausedBy.TryGetValue(name, out var pause);
            limits.TryGetValue(name, out var limit);
            queues.Add(new QueueInfo {
                Name = name,
                Waiting = (int)(count?.Waiting ?? 0),
                Running = (int)(count?.Running ?? 0),
                OldestOverdueAt = count?.OldestOverdue,
                PerNode = limit?.PerNode,
                AcrossNodes = limit?.AcrossNodes,
                PausedAt = pause?.PausedOnUtc,
                PauseNote = pause?.PauseNote
            });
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
            if (provider == StoreProvider.PostgreSql)
                await on.ExecuteAsync($"SELECT pg_advisory_xact_lock(hashtextextended({store.Tables.ClaimLock}, 0))", ct)
                    .ConfigureAwait(false);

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
    /// Resumes <paramref name="queue"/> in the caller's store, and wakes the workers of this node and, where hints are on,
    /// of the other nodes for it, so its due jobs start without waiting for a poll. A queue that is not paused stays as it
    /// is and wakes nobody.
    /// </summary>
    public async Task ResumeAsync(string queue, CancellationToken ct) {
        await using var store = JobStores.OpenForCaller(services, session, database);
        var deleted = await store.Session.ExecuteAsync(
                $"DELETE FROM {store.Tables.QueuePauses} WHERE queue = {queue}", ct)
            .ConfigureAwait(false);
        // Outside a transaction the delete committed when it returned; the module's operations open none.
        if (deleted > 0) hints.Resumed(store.Key, queue);
    }
}

/// <summary>The waiting and running jobs of one queue, and the due time of its oldest overdue one.</summary>
[SqlRecord("elarion_jobs")]
internal sealed partial record QueueCount {
    public required string Queue { get; init; }

    public required long Waiting { get; init; }

    public required long Running { get; init; }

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
