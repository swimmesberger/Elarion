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
    private IJobRunStore? _store;
    private Guid? _jobId;
    private Func<object, string?>? _answerOf;

    /// <inheritdoc />
    public bool IsJob => _command is not null;

    /// <inheritdoc />
    public Guid? JobId => _jobId;

    /// <summary>
    /// The schedule whose job this scope runs in a tenant's store, or <see langword="null"/> (spec 0069, FR-023): set by
    /// the worker before it dispatches. Such a job runs once per tenant already, so the loop across tenants, which is
    /// resolved from this scope, refuses to start in it. A job in the application's own store is not marked.
    /// </summary>
    public string? ScheduleInTenant { get; set; }

    /// <summary>Whether the job keeps its handler's answer, for who enqueued it for a parent (<see cref="IJobStore"/>).</summary>
    public bool ExpectsAnswer => _answerOf is not null;

    /// <summary>
    /// The JSON of the success value of the dispatched command's response, for <see cref="IJobEndObserver"/>;
    /// <see langword="null"/> before the handler succeeded, for a value without content, or for any other job.
    /// </summary>
    public string? Answer { get; private set; }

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
    /// <param name="store">
    /// Stores the run's progress and state (spec 0082); <see langword="null"/> for a run without a store, a test's, whose
    /// reports and saves then do nothing and whose loads answer nothing.
    /// </param>
    /// <exception cref="InvalidOperationException">The scope already runs a job: a run has a scope of its own.</exception>
    public void Begin(object command, Guid jobId, int attempt, IJobCompletion completion, DateTimeOffset? plannedFor = null,
        IJobRunStore? store = null) {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentNullException.ThrowIfNull(completion);
        ArgumentOutOfRangeException.ThrowIfLessThan(attempt, 1);
        if (_command is not null)
            throw new InvalidOperationException(
                "This scope already runs a job; the run of a job needs a scope of its own.");

        _command = command;
        _completion = completion;
        _store = store;
        _jobId = jobId;
        Attempt = attempt;
        PlannedFor = plannedFor;
    }

    /// <summary>
    /// Lets the job keep the answer of its handler, written by <paramref name="answerOf"/>: the worker calls it before the
    /// dispatch for a job with a parent.
    /// </summary>
    public void ExpectAnswer(Func<object, string?> answerOf) {
        ArgumentNullException.ThrowIfNull(answerOf);
        _answerOf = answerOf;
    }

    /// <summary>
    /// Keeps the answer of the dispatched command's successful <paramref name="response"/>, once: the completion stage
    /// before it marks the job done, or the generated dispatch of a <c>[NoTransaction]</c> job.
    /// </summary>
    /// <exception cref="InvalidOperationException">The answer cannot be written as JSON.</exception>
    public void Answered<TResponse>(TResponse response) {
        if (_answerOf is not { } answerOf || Answer is not null || response is null) return;

        try {
            Answer = answerOf(response);
        }
        catch (Exception ex) when (ex is NotSupportedException or InvalidOperationException or System.Text.Json.JsonException) {
            throw new InvalidOperationException(
                $"The answer of the job {_jobId} cannot be kept for who waits for it: {ex.Message} The "
                + "answer's type needs JSON metadata in the composed host: make it a type of a composed module.", ex);
        }
    }

    /// <summary>
    /// Whether <paramref name="request"/> is the very command instance the worker dispatched in this scope, or the event a
    /// delivery hands to its consumer. An event that is a struct has no instance the consumer's pipeline would keep, so it
    /// is told by its value.
    /// </summary>
    public bool IsDispatched(object? request) {
        if (_command is not EventDelivery { Event: var delivered }) return _command is not null && ReferenceEquals(_command, request);

        return ReferenceEquals(delivered, request) || delivered is ValueType && delivered.Equals(request);
    }

    /// <summary>Forgets an earlier completion, when the stage starts a run of the handler's transaction.</summary>
    public void StartTransactionRun() {
        CompletedInTransaction = false;
        // The handler runs again, and so answers again.
        Answer = null;
    }

    /// <summary>
    /// Marks the job done in the open transaction. Throws when the attempt was taken over, so the transaction rolls back
    /// and nothing of the late run takes effect.
    /// </summary>
    /// <exception cref="JobTakenOverException">The job no longer belongs to this attempt.</exception>
    public async ValueTask CompleteAsync(CancellationToken ct) {
        var completion = _completion ?? throw new InvalidOperationException("This scope runs no job.");
        if (!await completion.CompleteAsync(Answer, ct).ConfigureAwait(false))
            throw new JobTakenOverException(_jobId!.Value, Attempt);

        CompletedInTransaction = true;
    }

    /// <inheritdoc />
    public ValueTask ReportAsync(int? percent, string? text, CancellationToken ct = default) {
        // Checked outside a job too, so a test that calls the handler directly finds a wrong report.
        if (percent is < 0 or > 100)
            throw new ArgumentOutOfRangeException(nameof(percent), percent,
                "A job's progress is a percentage from 0 to 100, or null when the job cannot tell.");

        if (text is { Length: > IJobContext.MaxProgressTextLength })
            throw new ArgumentOutOfRangeException(nameof(text), text.Length,
                $"A job's progress text is at most {IJobContext.MaxProgressTextLength} characters, a status line such as "
                + "\"page 4 of 10\"; this one has " + text.Length + ".");

        return _store is { } store ? store.ReportAsync(percent, text, ct) : ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    public ValueTask SaveAsync<T>(T state, CancellationToken ct = default) where T : class {
        ArgumentNullException.ThrowIfNull(state);
        return _store is { } store ? store.SaveAsync(state, ct) : ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    public ValueTask<T?> LoadAsync<T>(CancellationToken ct = default) where T : class {
        return _store is { } store ? store.LoadAsync<T>(ct) : ValueTask.FromResult<T?>(null);
    }
}

/// <summary>
/// Stores the progress and the state of one run of a job (spec 0082, FR-022 to FR-024): the job store provides it per
/// run, beside its <see cref="IJobCompletion"/>. <see cref="JobRun"/> checks the arguments and calls it only inside a job.
/// </summary>
internal interface IJobRunStore {
    /// <summary>Stores the progress, throttled; the arguments are checked.</summary>
    ValueTask ReportAsync(int? percent, string? text, CancellationToken ct);

    /// <summary>Stores the state on the scope's session.</summary>
    ValueTask SaveAsync<T>(T state, CancellationToken ct) where T : class;

    /// <summary>Reads the state on the scope's session.</summary>
    ValueTask<T?> LoadAsync<T>(CancellationToken ct) where T : class;
}

/// <summary>
/// Marks the job of a run done in the open transaction of its handler (ADR-0221): one update of the job's row, guarded by
/// its id, its worker and its attempt. The job store provides it per run; tests use a fake.
/// </summary>
internal interface IJobCompletion {
    /// <summary>
    /// Marks the job done, with the <paramref name="answer"/> of a job with a parent, or none; <see langword="false"/> when no
    /// row of this id, worker and attempt is left, because another worker took the job over.
    /// </summary>
    ValueTask<bool> CompleteAsync(string? answer, CancellationToken ct);
}
