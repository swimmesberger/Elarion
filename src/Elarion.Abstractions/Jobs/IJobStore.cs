using Elarion.Abstractions.Hosting;

namespace Elarion.Abstractions.Jobs;

/// <summary>
/// The side of the job store for a package that builds a layer on jobs (ADR-0275, point 2), such as the workflows, whose
/// steps may run as jobs. An application uses <see cref="IJobs"/>.
/// </summary>
/// <remarks>
/// Scoped, as <see cref="IJobs"/> is: every call runs on the scope's SQL session, in its transaction when one is open, and
/// in the scope's tenant.
/// </remarks>
[UsesCapability(ElarionCapability.Jobs)]
public interface IJobStore {
    /// <summary>The composed job whose handler takes <paramref name="commandType"/>, or <see langword="null"/>.</summary>
    JobDescriptor? Find(Type commandType);

    /// <summary>
    /// Enqueues <paramref name="command"/> as the job <paramref name="id"/>, for <paramref name="parentId"/>, by every rule
    /// its handler declares.
    /// </summary>
    /// <param name="command">The command; the type of the instance names its job.</param>
    /// <param name="id">The job's id, chosen by the caller; no job of the store may have it.</param>
    /// <param name="parentId">
    /// What the job works for, in the caller's own tables. The job keeps its handler's answer, and each
    /// <see cref="IJobEndObserver"/> is told of its end.
    /// </param>
    /// <param name="ct">Cancels the enqueue.</param>
    /// <returns>
    /// The job that will run the command. Another id than <paramref name="id"/> says that the job's <see cref="WhenWaiting"/>
    /// rule gave the command to a job that waited; a caller that needs a job of its own rolls its transaction back.
    /// </returns>
    /// <exception cref="InvalidOperationException">No composed job takes the command.</exception>
    ValueTask<EnqueuedJob> EnqueueAsync(object command, Guid id, Guid parentId, CancellationToken ct = default);

    /// <summary>Deletes the jobs of <paramref name="ids"/> that have ended, so a new job may have such an id.</summary>
    /// <returns>How many it deleted. A job that waits or runs stays.</returns>
    ValueTask<int> DeleteEndedAsync(IReadOnlyCollection<Guid> ids, CancellationToken ct = default);
}

/// <summary>
/// Told of the end of every job that was enqueued for a parent (<see cref="IJobStore.EnqueueAsync"/>), in the transaction
/// that ends the job: what the observer writes on the scope's SQL session commits with the end, or not at all.
/// </summary>
/// <remarks>
/// Register it as a singleton with <c>TryAddEnumerable</c>. It gets the scope of the end, inside the job's tenant. An
/// exception rolls the end back, and the job runs again: write what the end means to the parent, and nothing that may fail
/// for another reason.
/// </remarks>
public interface IJobEndObserver {
    /// <summary>Called once per committed end; it may be called again for an end that rolled back.</summary>
    ValueTask EndedAsync(IServiceProvider services, JobEnd end, CancellationToken ct);
}

/// <summary>The end of a job with a parent, as <see cref="IJobEndObserver"/> gets it.</summary>
/// <param name="Id">The job's id.</param>
/// <param name="Name">The name it was stored under.</param>
/// <param name="ParentId">The parent it was enqueued for.</param>
/// <param name="State">How it ended: any state but waiting and running.</param>
/// <param name="Error">Its last error, unless it succeeded.</param>
/// <param name="Answer">The JSON of its handler's success value; <see langword="null"/> for a value without content.</param>
public sealed record JobEnd(Guid Id, string Name, Guid ParentId, JobState State, AppError? Error, string? Answer);
