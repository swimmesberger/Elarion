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
    private Guid? _stepId;

    /// <inheritdoc />
    public bool IsJob => _command is not null;

    /// <inheritdoc />
    /// <remarks>
    /// Inside a step of a workflow run (spec 0083, FR-011) the step's id, which is the same in every attempt of the
    /// step; <see cref="RunJobId"/> keeps the id of the run's own job.
    /// </remarks>
    public Guid? JobId => _stepId ?? _jobId;

    /// <summary>The id of the job the worker started in this scope, also inside a step of a workflow run.</summary>
    public Guid? RunJobId => _jobId;

    /// <summary>
    /// Whether the attempt is the job's last: a failure of it ends the job as failed rather than waiting for another
    /// attempt. Set by the worker before it dispatches; a workflow run records a step that keeps failing on it (spec 0083).
    /// </summary>
    public bool IsLastAttempt { get; set; }

    /// <summary>
    /// Whether the error the dispatch answers ends the job for good, whatever its kind: set by a workflow run whose method
    /// answered an error or broke a rule of workflows (spec 0083, FR-024), which trying again cannot change. The worker
    /// then writes the job as failed without another attempt.
    /// </summary>
    public bool FailsForGood { get; set; }

    /// <summary>
    /// Whether the run is one of the test support's drain (spec 0068, FR-049), where a workflow run replays its method a
    /// second time after each advance and fails the test when the steps differ (spec 0083, FR-041).
    /// </summary>
    public bool IsTestDrain { get; set; }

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
    /// Makes <see cref="JobId"/> answer <paramref name="stepId"/> until the returned scope is disposed: a step of a
    /// workflow run (spec 0083, FR-011), whose handler takes the step's id as its idempotency key. Reports, saves and loads
    /// of state are refused inside a step, which has no row of its own.
    /// </summary>
    /// <exception cref="InvalidOperationException">The scope runs no job, or a step already.</exception>
    public IDisposable EnterStep(Guid stepId) {
        if (_command is null) throw new InvalidOperationException("This scope runs no job.");
        if (_stepId is not null) throw new InvalidOperationException("A step of this run has not ended: steps run one after the other.");

        _stepId = stepId;
        return new StepScope(this);
    }

    /// <summary>
    /// Holds the job's row in the open transaction while this attempt owns it, so what the transaction writes commits only
    /// while the run is this attempt's: a workflow step's record (spec 0083, FR-010). Throws when another worker took the
    /// job over.
    /// </summary>
    /// <exception cref="JobTakenOverException">The job no longer belongs to this attempt.</exception>
    public async ValueTask HoldAsync(CancellationToken ct) {
        var completion = _completion ?? throw new InvalidOperationException("This scope runs no job.");
        if (!await completion.HoldAsync(ct).ConfigureAwait(false))
            throw new JobTakenOverException(_jobId!.Value, Attempt);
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

        // A step of a workflow run has no row whose progress it could tell.
        if (_stepId is not null) return ValueTask.CompletedTask;

        return _store is { } store ? store.ReportAsync(percent, text, ct) : ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    public ValueTask SaveAsync<T>(T state, CancellationToken ct = default) where T : class {
        ArgumentNullException.ThrowIfNull(state);
        ThrowInStep();
        return _store is { } store ? store.SaveAsync(state, ct) : ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    public ValueTask<T?> LoadAsync<T>(CancellationToken ct = default) where T : class {
        ThrowInStep();
        return _store is { } store ? store.LoadAsync<T>(ct) : ValueTask.FromResult<T?>(null);
    }

    private void ThrowInStep() {
        if (_stepId is not null)
            throw new InvalidOperationException(
                "A step of a workflow run has no saved state of its own: its record is its answer. Keep what a step must "
                + "go on from in the application's tables, keyed by IJobContext.JobId, the step's id.");
    }

    private sealed class StepScope(JobRun run) : IDisposable {
        public void Dispose() {
            run._stepId = null;
        }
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
    /// Marks the job done; <see langword="false"/> when no row of this id, worker and attempt is left, because another
    /// worker took the job over.
    /// </summary>
    ValueTask<bool> CompleteAsync(CancellationToken ct);

    /// <summary>
    /// Holds the job's row in the open transaction while this attempt owns it (a share lock on PostgreSQL, the one writer
    /// on SQLite); <see langword="false"/> when no row of this id, worker and attempt is left.
    /// </summary>
    ValueTask<bool> HoldAsync(CancellationToken ct);
}
