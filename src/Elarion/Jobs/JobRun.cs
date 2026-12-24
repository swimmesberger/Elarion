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
    private Func<object, string?>? _answerOf;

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
    /// Whether the error the dispatch answers ends the job as cancelled: set by a workflow run that was cancelled (spec
    /// 0083, FR-028), once it ran the undos it was asked to run. The worker then writes the job as cancelled.
    /// </summary>
    public bool EndsCancelled { get; set; }

    /// <summary>
    /// The schedule whose job this scope runs in a tenant's store, or <see langword="null"/> (spec 0069, FR-023): set by
    /// the worker before it dispatches. Such a job runs once per tenant already, so the loop across tenants, which is
    /// resolved from this scope, refuses to start in it. A job in the application's own store is not marked.
    /// </summary>
    public string? ScheduleInTenant { get; set; }

    /// <summary>
    /// Whether the run is one of the test support's drain (spec 0068, FR-049), where a workflow run replays its method a
    /// second time after each advance and fails the test when the steps differ (spec 0083, FR-041).
    /// </summary>
    public bool IsTestDrain { get; set; }

    /// <summary>
    /// What this attempt ends by waiting for: set by a workflow run that waits for a step's job, a signal or a time (spec
    /// 0083, FR-012, FR-018, FR-021). The worker then lets the job wait until <see cref="JobWait.Until"/>, without counting
    /// a failure; the job store's own kind of wait may make it due at once when what it waits for already happened.
    /// </summary>
    public JobWait? Wait { get; private set; }

    /// <summary>Whether the job keeps its handler's answer: it is a step of a workflow run (spec 0083, FR-012).</summary>
    public bool ExpectsAnswer => _answerOf is not null;

    /// <summary>
    /// The JSON of the success value of the dispatched command's response, kept for the workflow run that waits for this
    /// job; <see langword="null"/> before the handler succeeded, for a value without content, or for any other job.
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
    /// Lets the job keep the answer of its handler, written by <paramref name="answerOf"/>: the worker calls it before the
    /// dispatch for a job that is a step of a workflow run (spec 0083, FR-012).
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
                $"The answer of the job {_jobId} cannot be kept for the workflow run that waits for it: {ex.Message} A "
                + "step's answer type needs JSON metadata in the composed host: make it a type of a composed module.", ex);
        }
    }

    /// <summary>
    /// Makes the attempt end by waiting: a workflow run that waits for a step's job, a signal or a time (spec 0083, FR-012,
    /// FR-018, FR-021).
    /// </summary>
    public void WaitFor(JobWait wait) {
        ArgumentNullException.ThrowIfNull(wait);
        Wait = wait;
    }

    /// <summary>
    /// Holds the job's row in the open transaction while this attempt owns it, so what the transaction writes commits only
    /// while the run is this attempt's: a workflow step's record (spec 0083, FR-010). Throws when another worker took the
    /// job over.
    /// </summary>
    /// <returns>
    /// Whether someone asked the job to stop (<c>IJobs.CancelAsync</c>, or a workflow run's cancel, FR-028): a workflow run
    /// sends no further step then, also before the worker's lease renewal cancels its token.
    /// </returns>
    /// <exception cref="JobTakenOverException">The job no longer belongs to this attempt.</exception>
    public async ValueTask<bool> HoldAsync(CancellationToken ct) {
        var completion = _completion ?? throw new InvalidOperationException("This scope runs no job.");
        return await completion.HoldAsync(ct).ConfigureAwait(false) switch {
            JobHold.TakenOver => throw new JobTakenOverException(_jobId!.Value, Attempt),
            JobHold.StopRequested => true,
            _ => false
        };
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
/// How an attempt ends by waiting (spec 0083, FR-022): the job waits, not running and outside its queue's limit, until
/// <see cref="Until"/>. The job store derives its own kinds, which look under the lock of the end whether what the job
/// waits for already happened, and then make it due at once.
/// </summary>
/// <param name="until">When the job is due again by itself; a time no clock reaches when only an event makes it due.</param>
internal class JobWait(DateTimeOffset until) {
    /// <summary>When the job is due again by itself.</summary>
    public DateTimeOffset Until { get; } = until;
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
    /// Marks the job done, with the <paramref name="answer"/> it keeps for the workflow run that waits for it (spec 0083,
    /// FR-012), or none; <see langword="false"/> when no row of this id, worker and attempt is left, because another
    /// worker took the job over.
    /// </summary>
    ValueTask<bool> CompleteAsync(string? answer, CancellationToken ct);

    /// <summary>
    /// Holds the job's row in the open transaction while this attempt owns it (a share lock on PostgreSQL, the one writer
    /// on SQLite), and answers whether someone asked the job to stop; <see cref="JobHold.TakenOver"/> when no row of this
    /// id, worker and attempt is left.
    /// </summary>
    ValueTask<JobHold> HoldAsync(CancellationToken ct);
}

/// <summary>What <see cref="IJobCompletion.HoldAsync"/> found.</summary>
internal enum JobHold {
    /// <summary>The attempt holds its job's row.</summary>
    Held,

    /// <summary>The attempt holds its job's row, and someone asked the job to stop (its <c>cancel_requested</c>).</summary>
    StopRequested,

    /// <summary>Another worker took the job over: no row of this id, worker and attempt is left.</summary>
    TakenOver
}
