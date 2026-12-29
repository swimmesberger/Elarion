using System.ComponentModel;
using Elarion.Abstractions;
using Elarion.Abstractions.Auditing;
using Elarion.Abstractions.Jobs;
using Elarion.Abstractions.Pipeline;

namespace Elarion.Jobs.Operations;

/// <summary>Lists the queues.</summary>
public sealed record ListQueues : IQuery;

/// <summary>The queues of the store, by name.</summary>
public sealed record QueueList {
    /// <summary>Each queue with its waiting and running jobs, its oldest overdue job, its limits, its priority, its weight, its pause and its hold.</summary>
    public required IReadOnlyList<QueueInfo> Queues { get; init; }
}

/// <summary>One queue as <c>jobs.queues.list</c> answers it.</summary>
public sealed record QueueInfo {
    /// <summary>
    /// The queue's name, as a job declares it (<see cref="JobAttribute.Queue"/>, <see cref="JobAttribute.OtherQueues"/>).
    /// </summary>
    public required string Name { get; init; }

    /// <summary>The jobs that wait in the queue, due or not: the caller's, in a tenant.</summary>
    public required int Waiting { get; init; }

    /// <summary>The jobs of the queue that run now, on any node: the caller's, in a tenant.</summary>
    public required int Running { get; init; }

    /// <summary>
    /// The due time of the oldest waiting job whose due time has passed: how long the queue's work has waited for a place.
    /// <see langword="null"/> when no waiting job is due.
    /// </summary>
    public DateTimeOffset? OldestOverdueAt { get; init; }

    /// <summary>
    /// How many of the queue's jobs one node runs at once, as the answering node is configured
    /// (<c>Elarion:Queues:ByName</c>); <see langword="null"/> for no limit of its own.
    /// </summary>
    public int? PerNode { get; init; }

    /// <summary>
    /// How many of the queue's jobs run at once across all nodes, as the answering node is configured;
    /// <see langword="null"/> for no limit.
    /// </summary>
    public int? AcrossNodes { get; init; }

    /// <summary>
    /// The queue's priority, as the answering node is configured (<c>Elarion:Queues:ByName:{name}:Priority</c>, spec 0084):
    /// a node serves a queue of a higher priority first, and the queues below get the places that remain. 0 unless set.
    /// </summary>
    public int Priority { get; init; }

    /// <summary>
    /// The queue's weight, as the answering node is configured (<c>Elarion:Queues:ByName:{name}:Weight</c>, spec 0093): the
    /// queues of one priority share the jobs a node starts in proportion to their weights. 1 unless set.
    /// </summary>
    public int Weight { get; init; } = 1;

    /// <summary>When an operator paused the queue; <see langword="null"/> when it is not paused.</summary>
    public DateTimeOffset? PausedAt { get; init; }

    /// <summary>Why the queue is paused, as the operator wrote it; <see langword="null"/> for none.</summary>
    public string? PauseNote { get; init; }

    /// <summary>
    /// Until when a job holds the queue because the service it calls is busy (<see cref="AppError.RetryAfter"/>, spec
    /// 0092): no node starts a job of the queue before. <see langword="null"/> when the queue is not held.
    /// </summary>
    public DateTimeOffset? HeldUntil { get; init; }

    /// <summary>Why the queue is held, as the job said it; <see langword="null"/> when the queue is not held.</summary>
    public string? HoldReason { get; init; }
}

/// <summary>
/// Lists the queues of the store the caller works on: every queue a job of the application names, a stored job waits or
/// runs in, or a pause or a hold names, by name, each with its waiting and running jobs, the due time of its oldest
/// overdue job, its limits, its priority, its weight, its pause and its hold. In a tenant the counts are that tenant's
/// jobs; a pause and a hold are the store's. In no tenant they are every tenant's, for a caller with <see cref="JobsModule.AllTenants"/>.
/// </summary>
[Operation(JobsModule.ListQueues, Transports = JobsModule.Transports)]
[Description("Lists the job queues with their waiting and running jobs, the due time of the oldest overdue job, their limits, their priority, their weight, their pause and until when a job holds them.")]
[ProducesError(JobsErrors.TenantRequired, ErrorKind.Forbidden)]
internal sealed class ListQueuesHandler(JobQueues queues, IServiceProvider services) : IHandler<ListQueues, Result<QueueList>> {
    /// <inheritdoc />
    public async ValueTask<Result<QueueList>> HandleAsync(ListQueues query, CancellationToken ct) {
        if (JobsModule.OutsideTenant(services) is { } outside) return outside;

        return new QueueList { Queues = await queues.ListAsync(null, ct).ConfigureAwait(false) };
    }
}

/// <summary>Pauses a queue.</summary>
public sealed record PauseQueue : ICommand {
    /// <summary>The queue's name.</summary>
    [Description("The name of the queue.")]
    public required string Name { get; init; }

    /// <summary>Why the queue is paused, shown with it; <see langword="null"/> for none.</summary>
    [Description("Why the queue is paused, shown with it; at most 1000 characters.")]
    public string? Note { get; init; }
}

/// <summary>
/// Stops every node from starting a job of a queue until <c>jobs.queues.resume</c>, with a note; it holds across restarts
/// and deployments. Jobs that run go on, an enqueue into the queue is accepted, and a job that fails meanwhile waits for
/// its retry in the queue. Pausing a paused queue replaces its note and keeps the time of its first pause. Answers the
/// queue as it is now.
/// </summary>
/// <remarks>
/// <para>
/// Once the call answers, no node starts a job of the queue: the pause commits between two claims, and a claim reads it in
/// the statement that looks for the queue's due jobs. A name no job of this build names is accepted, so an operator can
/// pause a queue before the deployment whose jobs name it.
/// </para>
/// <para>
/// The pause is the store's, as a schedule's is. Under a store per tenant it pauses the queue in the caller's tenant, and
/// in no tenant or the system scope in the application's own store; the other stores' queues of the name go on. In a
/// store that several tenants share the queue holds the jobs of every tenant, so a caller in a tenant is refused
/// (<see cref="JobsErrors.ApplicationWide"/>): pause it in no tenant, with the permission <see cref="JobsModule.AllTenants"/>, or in
/// the system scope.
/// </para>
/// </remarks>
[Operation(JobsModule.PauseQueue, Transports = JobsModule.Transports)]
[NoTransaction]
[Auditable(RequiresTrail = false)]
[Description("Pauses a job queue on every node, with a note that says why, until it is resumed. Running jobs go on and enqueues are accepted.")]
[ProducesError(JobsErrors.InvalidRequest, ErrorKind.Validation)]
[ProducesError(JobsErrors.ApplicationWide, ErrorKind.Forbidden)]
[ProducesError(JobsErrors.TenantRequired, ErrorKind.Forbidden)]
internal sealed class PauseQueueHandler(JobQueues queues, IAuditScope audit, IServiceProvider services)
    : IHandler<PauseQueue, Result<QueueInfo>> {
    /// <inheritdoc />
    public async ValueTask<Result<QueueInfo>> HandleAsync(PauseQueue command, CancellationToken ct) {
        if (Queue.Refuse(queues, command.Name, services) is { } refused) return refused;
        if (command.Note is { Length: > JobsModule.MaxNoteLength })
            return AppError.Validation($"A pause note has at most {JobsModule.MaxNoteLength} characters.",
                JobsErrors.InvalidRequest);

        audit.SetResourceId(command.Name);
        if (command.Note is not null) audit.AddDetail("note", command.Note);
        await queues.PauseAsync(command.Name, command.Note, ct).ConfigureAwait(false);
        return await Queue.ReadAsync(queues, command.Name, ct).ConfigureAwait(false);
    }
}

/// <summary>Resumes a paused or held queue.</summary>
public sealed record ResumeQueue : ICommand {
    /// <summary>The queue's name.</summary>
    [Description("The name of the queue.")]
    public required string Name { get; init; }
}

/// <summary>
/// Lets every node start the jobs of a paused queue again, or of one that a job holds because its service is busy (spec
/// 0092): its due jobs start at once, on this node and, where nodes wake each other, on the others. A postponed job of the
/// queue still waits for its own time. A queue that is neither paused nor held stays as it is. Answers the queue as it is
/// now; the same rules of tenants as <c>jobs.queues.pause</c>.
/// </summary>
[Operation(JobsModule.ResumeQueue, Transports = JobsModule.Transports)]
[NoTransaction]
[Auditable(RequiresTrail = false)]
[Description("Resumes a paused or held job queue on every node; its due jobs start at once.")]
[ProducesError(JobsErrors.InvalidRequest, ErrorKind.Validation)]
[ProducesError(JobsErrors.ApplicationWide, ErrorKind.Forbidden)]
[ProducesError(JobsErrors.TenantRequired, ErrorKind.Forbidden)]
internal sealed class ResumeQueueHandler(JobQueues queues, IAuditScope audit, IServiceProvider services)
    : IHandler<ResumeQueue, Result<QueueInfo>> {
    /// <inheritdoc />
    public async ValueTask<Result<QueueInfo>> HandleAsync(ResumeQueue command, CancellationToken ct) {
        if (Queue.Refuse(queues, command.Name, services) is { } refused) return refused;

        audit.SetResourceId(command.Name);
        await queues.ResumeAsync(command.Name, ct).ConfigureAwait(false);
        return await Queue.ReadAsync(queues, command.Name, ct).ConfigureAwait(false);
    }
}

// What the queue changes share: the rules of tenants, the name's check and the read after a change.
internal static class Queue {
    public static AppError? Refuse(JobQueues queues, string name, IServiceProvider services) {
        if (JobsModule.OutsideTenant(services) is { } outside) return outside;
        if (name.Length is 0 or > JobsModule.MaxNameLength)
            return AppError.Validation($"A queue's name has 1 to {JobsModule.MaxNameLength} characters.",
                JobsErrors.InvalidRequest);

        return queues.CrossesTenants
            ? AppError.Forbidden(
                $"The queue '{name}' holds the jobs of every tenant of the store: pause or resume it in no tenant, with "
                + $"the permission {JobsModule.AllTenants}, or in the system scope.", JobsErrors.ApplicationWide)
            : null;
    }

    public static async ValueTask<Result<QueueInfo>> ReadAsync(JobQueues queues, string name, CancellationToken ct) {
        return (await queues.ListAsync(name, ct).ConfigureAwait(false))[0];
    }
}
