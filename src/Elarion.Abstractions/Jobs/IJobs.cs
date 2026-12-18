namespace Elarion.Abstractions.Jobs;

/// <summary>
/// Enqueues, follows, cancels and runs again the jobs of the application (ADR-0221): commands whose handler declares
/// <see cref="JobAttribute"/>. Inject it into a handler or a service; it is scoped, like the unit of work it writes in.
/// </summary>
/// <remarks>
/// <para>
/// An enqueue inside a unit of work (the transaction of a command) writes the job in that transaction: workers see it
/// when the command commits, and it does not exist when the command rolls back. Outside a unit of work the job is
/// stored when the call returns. Cancelling and running again inside a unit of work take effect when it commits.
/// </para>
/// <para>
/// The build rejects an enqueue of a command whose handler in the same compilation has no <c>[Job]</c>
/// (<c>ELJOB004</c>). An enqueue the build cannot judge, of a type parameter or of a command of another assembly,
/// throws when no composed handler with <c>[Job]</c> takes the command.
/// </para>
/// <para>
/// A job belongs to the tenant it was enqueued in. Called in a tenant, <see cref="GetAsync"/>, <see cref="CancelAsync"/>
/// and <see cref="RetryAsync"/> find only that tenant's jobs: a job of another tenant, or of none, answers as an id that
/// does not exist, also when all tenants share one database. Called in no tenant or in the system scope, they find every
/// job of the store.
/// </para>
/// </remarks>
/// <example>
/// <code>
/// public sealed class CreateInvoice(ISqlSession sql, IJobs jobs) : IHandler&lt;CreateInvoice.Command, Result&lt;Guid&gt;&gt; {
///     public async ValueTask&lt;Result&lt;Guid&gt;&gt; HandleAsync(Command command, CancellationToken ct) {
///         var id = Guid.CreateVersion7();
///         await sql.InsertAsync(new Invoice { Id = id, … }, ct);
///         await jobs.EnqueueAsync(new SendInvoiceEmail.Command { InvoiceId = id }, ct);
///         return id;
///     }
/// }
/// </code>
/// </example>
public interface IJobs {
    /// <summary>Enqueues <paramref name="command"/> as a job that is due now.</summary>
    /// <param name="command">The command its <c>[Job]</c> handler runs; stored as JSON until the job is deleted.</param>
    /// <param name="ct">Cancels the enqueue.</param>
    /// <typeparam name="TCommand">The command type, whose handler declares <see cref="JobAttribute"/>.</typeparam>
    /// <returns>The job's id, and whether it was created or a waiting one was kept, replaced or merged.</returns>
    /// <exception cref="InvalidOperationException">No composed handler with <c>[Job]</c> takes <typeparamref name="TCommand"/>.</exception>
    ValueTask<EnqueuedJob> EnqueueAsync<TCommand>(TCommand command, CancellationToken ct = default)
        where TCommand : class, ICommand;

    /// <summary>Enqueues <paramref name="command"/> as a job due when <paramref name="options"/> say.</summary>
    /// <param name="command">The command its <c>[Job]</c> handler runs; stored as JSON until the job is deleted.</param>
    /// <param name="options">The due time or the delay; not both.</param>
    /// <param name="ct">Cancels the enqueue.</param>
    /// <typeparam name="TCommand">The command type, whose handler declares <see cref="JobAttribute"/>.</typeparam>
    /// <returns>The job's id, and whether it was created or a waiting one was kept, replaced or merged.</returns>
    /// <exception cref="ArgumentException"><paramref name="options"/> name both a due time and a delay.</exception>
    /// <exception cref="InvalidOperationException">No composed handler with <c>[Job]</c> takes <typeparamref name="TCommand"/>.</exception>
    ValueTask<EnqueuedJob> EnqueueAsync<TCommand>(TCommand command, JobOptions options, CancellationToken ct = default)
        where TCommand : class, ICommand;

    /// <summary>
    /// The job with <paramref name="id"/> as the store holds it, on any node: its state, attempts, due time, start, end
    /// and last error. For a page that follows a long job, or a command that must know whether a job already ran.
    /// </summary>
    /// <param name="id">The id an enqueue answered.</param>
    /// <param name="ct">Cancels the read.</param>
    /// <returns>
    /// The job, or <see langword="null"/> when no job has the id, it ended and was deleted after its retention, or, called
    /// in a tenant, it is a job of another tenant or of none.
    /// </returns>
    ValueTask<JobInfo?> GetAsync(Guid id, CancellationToken ct = default);

    /// <summary>
    /// Cancels the job with <paramref name="id"/>: a waiting job never runs; a running job's cancellation token is
    /// cancelled on the node that runs it, and the job ends as cancelled when its handler stops for it.
    /// </summary>
    /// <param name="id">The id an enqueue answered.</param>
    /// <param name="ct">Cancels the request, not the job.</param>
    /// <returns>
    /// Whether the job was cancelled, asked to stop, or had already ended; <see cref="JobCancelOutcome.NotFound"/>, with
    /// nothing changed, for a job of another tenant or of none when called in a tenant.
    /// </returns>
    ValueTask<JobCancelOutcome> CancelAsync(Guid id, CancellationToken ct = default);

    /// <summary>
    /// Lets a failed, interrupted or cancelled job wait again, due now and with a fresh number of attempts, as if it
    /// were new. For an operator who fixed what made it fail, or who decided that an interrupted job may run again.
    /// </summary>
    /// <param name="id">The id an enqueue answered.</param>
    /// <param name="ct">Cancels the request.</param>
    /// <returns>
    /// Whether the job waits again; refused when it has not ended, ended with success or as superseded, or when a newer job
    /// of its tenant, name and key waits under <see cref="WhenWaiting.Keep"/>, <see cref="WhenWaiting.Replace"/> or
    /// <see cref="WhenWaiting.Merge"/>. <see cref="JobRetryOutcome.NotFound"/>, with nothing changed, for a job of another
    /// tenant or of none when called in a tenant.
    /// </returns>
    ValueTask<JobRetryOutcome> RetryAsync(Guid id, CancellationToken ct = default);
}

/// <summary>When an enqueued job is due: at a time, or after a delay. Without either, it is due now.</summary>
/// <example>
/// <code>
/// await jobs.EnqueueAsync(new Remind.Command { OrderId = id }, new JobOptions { Delay = TimeSpan.FromDays(3) }, ct);
/// </code>
/// </example>
public sealed record JobOptions {
    /// <summary>The time before which the job does not start; one in the past is due now.</summary>
    public DateTimeOffset? DueAt { get; init; }

    /// <summary>How long from the enqueue, on the application's clock, before the job may start.</summary>
    public TimeSpan? Delay { get; init; }
}

/// <summary>What an enqueue did: the job's id, and whether it created the job or changed one that waited.</summary>
public sealed record EnqueuedJob {
    /// <summary>
    /// The id of the job that will run the command: the new one, or the waiting one that was kept, replaced or merged
    /// into. Follow, cancel or run it again with <see cref="IJobs"/>.
    /// </summary>
    public required Guid Id { get; init; }

    /// <summary>Whether the job was created, or a waiting one was kept, replaced or merged.</summary>
    public required EnqueueOutcome Outcome { get; init; }
}

/// <summary>What an enqueue did, by the <see cref="WhenWaiting"/> rule of the job.</summary>
public enum EnqueueOutcome {
    /// <summary>A new job waits.</summary>
    Created,

    /// <summary>A job of the name and key already waited and stays as it was, due at the earlier of the two times.</summary>
    Kept,

    /// <summary>A job of the name and key already waited and now carries the new command and due time.</summary>
    Replaced,

    /// <summary>A job of the name and key already waited and now carries the merged command and the new due time.</summary>
    Merged
}

/// <summary>Where a job stands.</summary>
public enum JobState {
    /// <summary>Not started yet, or waiting for its next attempt after a failure or an interrupted run.</summary>
    Waiting,

    /// <summary>A worker runs it.</summary>
    Running,

    /// <summary>Its handler succeeded.</summary>
    Succeeded,

    /// <summary>Its last attempt failed, or its handler answered an error that trying again cannot change.</summary>
    Failed,

    /// <summary>
    /// A dead process or a shutdown cut off a run of a job that must not start again unasked
    /// (<see cref="OnInterrupted.Fail"/>), or its process died three times.
    /// </summary>
    Interrupted,

    /// <summary>Someone cancelled it.</summary>
    Cancelled,

    /// <summary>It would have waited again while a newer job of its name and key waited in its place.</summary>
    Superseded
}

/// <summary>A job as the store holds it, answered by <see cref="IJobs.GetAsync"/>.</summary>
public sealed record JobInfo {
    /// <summary>The job's id.</summary>
    public required Guid Id { get; init; }

    /// <summary>The job's name, as its <see cref="JobAttribute"/> declared it when the job was enqueued.</summary>
    public required string Name { get; init; }

    /// <summary>The job's key (<c>scope:value</c>, or the scope alone), or <see langword="null"/> without a <see cref="JobKeyAttribute"/>.</summary>
    public string? Key { get; init; }

    /// <summary>The queue the job waits in.</summary>
    public required string Queue { get; init; }

    /// <summary>Where the job stands.</summary>
    public required JobState State { get; init; }

    /// <summary>How often a worker started it, an interrupted run included.</summary>
    public required int Attempts { get; init; }

    /// <summary>When the job was enqueued.</summary>
    public required DateTimeOffset EnqueuedAt { get; init; }

    /// <summary>The time before which the job does not start, or did not start.</summary>
    public required DateTimeOffset DueAt { get; init; }

    /// <summary>When the last attempt started; <see langword="null"/> before the first.</summary>
    public DateTimeOffset? StartedAt { get; init; }

    /// <summary>When the job ended; <see langword="null"/> while it waits or runs.</summary>
    public DateTimeOffset? EndedAt { get; init; }

    /// <summary>
    /// The time a run of a schedule was planned for, the latest of those it covers (<see cref="IJobContext.PlannedFor"/>);
    /// <see langword="null"/> for a job enqueued otherwise.
    /// </summary>
    public DateTimeOffset? PlannedFor { get; init; }

    /// <summary>
    /// The error of the last attempt that failed: the error its handler answered, or an internal error that names the
    /// exception it threw. <see langword="null"/> while no attempt failed.
    /// </summary>
    public AppError? LastError { get; init; }
}

/// <summary>What <see cref="IJobs.CancelAsync"/> did.</summary>
public enum JobCancelOutcome {
    /// <summary>The job waited, and now never runs.</summary>
    Cancelled,

    /// <summary>The job runs, and its cancellation token is being cancelled; it ends as cancelled when its handler stops.</summary>
    StopRequested,

    /// <summary>The job had already ended; nothing changed.</summary>
    AlreadyEnded,

    /// <summary>No job has the id, or, called in a tenant, the job is one of another tenant or of none; nothing changed.</summary>
    NotFound
}

/// <summary>What <see cref="IJobs.RetryAsync"/> did.</summary>
public enum JobRetryOutcome {
    /// <summary>The job waits again, due now, with a fresh number of attempts.</summary>
    Waiting,

    /// <summary>The job has not ended, or ended with success or as superseded; nothing changed.</summary>
    NotRetryable,

    /// <summary>A newer job of its tenant, name and key waits under a <see cref="WhenWaiting"/> rule; nothing changed.</summary>
    NewerWaits,

    /// <summary>No job has the id, or, called in a tenant, the job is one of another tenant or of none; nothing changed.</summary>
    NotFound
}
