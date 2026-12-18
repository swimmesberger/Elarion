using Elarion.Abstractions.Jobs;

namespace Elarion.Jobs;

/// <summary>
/// The scoped <see cref="IJobContext"/> (ADR-0221): it answers "no job" until a worker starts a job's run in its scope,
/// and then names the job, the attempt and the command instance the worker dispatched, which the completion stage
/// recognises.
/// </summary>
/// <remarks>
/// A worker creates a scope per run, calls <see cref="Begin"/> with the command it deserialized, and dispatches that very
/// instance. Every handler the job's handler calls in process shares the scope and so sees the same job, but only the
/// handler that receives the dispatched instance completes it (<see cref="Pipeline.JobCompletionDecorator{TRequest,TResponse}"/>).
/// </remarks>
internal sealed class JobRun : IJobContext {
    private object? _command;
    private IJobCompletion? _completion;

    /// <inheritdoc />
    public bool IsJob => _command is not null;

    /// <inheritdoc />
    public Guid? JobId { get; private set; }

    /// <inheritdoc />
    public int Attempt { get; private set; }

    /// <inheritdoc />
    public DateTimeOffset? PlannedFor { get; private set; }

    /// <summary>
    /// The type of the command the scope's job runs, by which the <see cref="JobCatalog"/> names its job;
    /// <see langword="null"/> outside a job. For the framework's own code that must know which job runs, such as the
    /// hand-out of tenancy, which runs only in a job of the application's own store (spec 0070, FR-013).
    /// </summary>
    public Type? CommandType => _command?.GetType();

    /// <summary>
    /// Whether the completion stage marked the job done in the handler's transaction in the last run of that
    /// transaction. The worker reads it with the handler's outcome: a success without it was never marked done.
    /// </summary>
    public bool CompletedInTransaction { get; private set; }

    /// <summary>Starts the run of a job in this scope.</summary>
    /// <param name="command">The command instance the worker dispatches next; the completion stage compares by reference.</param>
    /// <param name="jobId">The job's id.</param>
    /// <param name="attempt">The attempt the claim counted, starting at 1.</param>
    /// <param name="completion">Marks the job done in the handler's transaction, guarded by the attempt.</param>
    /// <param name="plannedFor">The time a schedule's run was planned for; <see langword="null"/> for any other job.</param>
    /// <exception cref="InvalidOperationException">The scope already runs a job: a run has a scope of its own.</exception>
    public void Begin(object command, Guid jobId, int attempt, IJobCompletion completion, DateTimeOffset? plannedFor = null) {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentNullException.ThrowIfNull(completion);
        ArgumentOutOfRangeException.ThrowIfLessThan(attempt, 1);
        if (_command is not null)
            throw new InvalidOperationException(
                "This scope already runs a job; the run of a job needs a scope of its own.");

        _command = command;
        _completion = completion;
        JobId = jobId;
        Attempt = attempt;
        PlannedFor = plannedFor;
    }

    /// <summary>Whether <paramref name="request"/> is the very command instance the worker dispatched in this scope.</summary>
    public bool IsDispatched(object? request) {
        return _command is not null && ReferenceEquals(_command, request);
    }

    /// <summary>Forgets an earlier completion, when the stage starts a run of the handler's transaction.</summary>
    public void StartTransactionRun() {
        CompletedInTransaction = false;
    }

    /// <summary>
    /// Marks the job done in the open transaction. Throws when the attempt was taken over, so the transaction rolls back
    /// and nothing of the late run takes effect.
    /// </summary>
    /// <exception cref="JobTakenOverException">The job no longer belongs to this attempt.</exception>
    public async ValueTask CompleteAsync(CancellationToken ct) {
        var completion = _completion ?? throw new InvalidOperationException("This scope runs no job.");
        if (!await completion.CompleteAsync(ct).ConfigureAwait(false))
            throw new JobTakenOverException(JobId!.Value, Attempt);

        CompletedInTransaction = true;
    }
}

/// <summary>
/// Marks the job of a run done in the open transaction of its handler (ADR-0221): one update of the job's row, guarded by
/// its id, its worker and its attempt. The job store provides it per run; tests use a fake.
/// </summary>
internal interface IJobCompletion {
    /// <summary>
    /// Marks the job done; <see langword="false"/> when no row of this id, worker and attempt is left, because another
    /// worker took the job over.
    /// </summary>
    ValueTask<bool> CompleteAsync(CancellationToken ct);
}
