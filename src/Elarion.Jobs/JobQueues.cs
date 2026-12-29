using Elarion.Abstractions.Hosting;
using Elarion.Abstractions.Jobs;
using Elarion.Abstractions.MultiTenancy;
using Elarion.Abstractions.Queues;
using Elarion.Queues;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using QueueInfo = Elarion.Jobs.Operations.QueueInfo;

namespace Elarion.Jobs;

/// <summary>
/// The queues of the store the caller works on, as far as jobs wait in them (spec 0082, FR-013 to FR-015): each with its
/// waiting and running jobs, its oldest overdue job, its limits, its priority and its pause; and the pause and the resume of a
/// queue. A job's queue is a queue of <c>Elarion.Queues</c>, whose <see cref="IQueueControl"/> does the work.
/// </summary>
/// <remarks>
/// A pause is per store, as a schedule's pause is: under a store per tenant a tenant's store and the tenant catalog each
/// have their own; in a store that several tenants share, a queue holds the jobs of every tenant, so only a caller in no
/// tenant or in the system scope pauses or resumes it (<see cref="CrossesTenants"/>).
/// </remarks>
[UsesCapability(ElarionCapability.Jobs)]
internal sealed class JobQueues(JobCatalog catalog, IOptionsMonitor<QueuesOptions> options, IServiceProvider services) {
    /// <summary>
    /// Whether a pause or a resume in the caller's scope would stop or start the jobs of other tenants
    /// (<see cref="JobStores.CrossesTenants"/>).
    /// </summary>
    public bool CrossesTenants => JobStores.CrossesTenants(services);

    /// <summary>
    /// The queues jobs of the store declare or wait in, and those someone paused, by name; or only <paramref name="only"/>.
    /// The counts are the caller's jobs (FR-012); a pause is the store's.
    /// </summary>
    public async Task<IReadOnlyList<QueueInfo>> ListAsync(string? only, CancellationToken ct) {
        await using var store = JobStores.OpenForCaller(services);
        var queues = await ReadAsync(store, catalog, services, only, ct).ConfigureAwait(false);
        var limits = options.CurrentValue.ByName;
        return [
            .. queues.Select(queue => {
                limits.TryGetValue(queue.Name, out var limit);
                return new QueueInfo {
                    Name = queue.Name,
                    Waiting = (int)queue.Waiting,
                    Running = (int)queue.Running,
                    OldestOverdueAt = queue.OldestOverdue,
                    PerNode = limit?.PerNode,
                    AcrossNodes = limit?.AcrossNodes,
                    Priority = limit?.Priority ?? 0,
                    Weight = limit?.Weight ?? 1,
                    PausedAt = queue.State?.PausedAt,
                    PauseNote = queue.State?.PauseNote,
                    HeldUntil = queue.State?.HeldUntil,
                    HoldReason = queue.State?.HoldReason
                };
            })
        ];
    }

    /// <summary>The queues of the store as the queue counts their jobs, for a caller in its tenant or in none.</summary>
    internal static async Task<IReadOnlyList<QueueState>> ReadAsync(JobStoreCall store, JobCatalog catalog, IServiceProvider services,
        string? only, CancellationToken ct) {
        var counts = await store.Queue.CountAsync(new MessageFilter {
            NamePrefix = JobMessages.Prefix, Queue = only, States = [MessageState.Waiting, MessageState.Blocked, MessageState.Running]
        }, ct).ConfigureAwait(false);
        var states = (await store.Services.GetRequiredService<IQueueControl>().ListAsync(ct).ConfigureAwait(false))
            .ToDictionary(static state => state.Queue, StringComparer.Ordinal);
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
            names.UnionWith(counts.Select(static count => count.Queue));
            // Someone may have paused one before its first job, or after the last job that declared it was removed. A queue of
            // the application's own messages is none of the jobs'.
            var ofJobs = DeclaredQueues.All(catalog.All);
            names.UnionWith(states.Values.Where(state => (!state.IsConsumed || ofJobs.Contains(state.Queue))
                                                         && (state.PausedAt ?? state.HeldUntil) is not null)
                .Select(static state => state.Queue));
        }

        return [
            .. names.Select(name => {
                var ofQueue = counts.Where(count => count.Queue == name).ToArray();
                return new QueueState(name, ofQueue.Where(static count => count.State != MessageState.Running).Sum(static count => count.Messages),
                    ofQueue.Where(static count => count.State == MessageState.Running).Sum(static count => count.Messages),
                    ofQueue.Min(static count => count.OldestDueAt), states.GetValueOrDefault(name));
            })
        ];
    }

    /// <summary>Pauses the queue; one that is paused keeps the time of its first pause and takes the new note.</summary>
    public async Task PauseAsync(string queue, string? note, CancellationToken ct) {
        await using var store = JobStores.OpenForCaller(services);
        await store.Services.GetRequiredService<IQueueControl>().PauseAsync(queue, note, ct).ConfigureAwait(false);
    }

    /// <summary>Ends the pause and the hold of the queue; its due jobs start at once.</summary>
    public async Task ResumeAsync(string queue, CancellationToken ct) {
        await using var store = JobStores.OpenForCaller(services);
        await store.Services.GetRequiredService<IQueueControl>().ResumeAsync(queue, ct).ConfigureAwait(false);
    }
}

/// <summary>A queue with its jobs, and what the queue itself knows of it.</summary>
internal sealed record QueueState(string Name, long Waiting, long Running, DateTimeOffset? OldestOverdue, Abstractions.Queues.QueueInfo? State);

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
