using Elarion.Abstractions.Jobs;
using Elarion.Queues;

namespace Elarion.Jobs;

/// <summary>
/// The scoped <see cref="IJobContext"/> (ADR-0221): it answers "no job" until the job store starts a job's run in its
/// scope. A job is a message of a queue (ADR-0268), so the attempt and the end of the run are the message's
/// (<see cref="MessageRun"/>); this adds what only a job has.
/// </summary>
/// <remarks>
/// Every handler the job's handler calls in process shares the scope and so sees the same job.
/// </remarks>
internal sealed class JobRun : IJobContext, IResponseSink {
    private object? _command;
    private MessageRun? _message;
    private IJobRunStore? _store;

    /// <inheritdoc />
    public bool IsJob => _command is not null;

    /// <inheritdoc />
    public Guid? JobId { get; private set; }

    /// <inheritdoc />
    public int Attempt => _message?.Attempt ?? 0;

    /// <inheritdoc />
    public DateTimeOffset? PlannedFor { get; private set; }

    /// <summary>
    /// The schedule whose job this scope runs in a tenant's store, or <see langword="null"/> (spec 0069, FR-023). Such a
    /// job runs once per tenant already, so the loop across tenants, which is resolved from this scope, refuses to start
    /// in it. A job in the application's own store is not marked.
    /// </summary>
    public string? ScheduleInTenant { get; set; }

    /// <summary>Whether someone may wait for the handler's answer (<see cref="IJobStore"/>).</summary>
    public bool ExpectsAnswer { get; private set; }

    /// <summary>The response of the dispatched command, once its handler succeeded and somebody may wait for it.</summary>
    public object? Answer { get; private set; }

    /// <summary>
    /// The type of the command the scope's job runs, by which the <see cref="JobCatalog"/> names its job;
    /// <see langword="null"/> outside a job. For the framework's own code that must know which job runs, such as the
    /// hand-out of tenancy, which runs only in a job of the application's own store (spec 0070, FR-013).
    /// </summary>
    public Type? CommandType => _command?.GetType();

    /// <summary>Starts the run of a job in the scope of its message.</summary>
    /// <param name="command">The command the job runs.</param>
    /// <param name="jobId">The job's id, which is its message's.</param>
    /// <param name="message">The run of its message.</param>
    /// <param name="plannedFor">The time of the schedule that enqueued it, or <see langword="null"/>.</param>
    /// <param name="store">Where its progress and state are kept.</param>
    /// <param name="expectsAnswer">Whether the answer is kept for who waits for the job.</param>
    /// <exception cref="InvalidOperationException">The scope already runs a job.</exception>
    public void Begin(object command, Guid jobId, MessageRun message, DateTimeOffset? plannedFor = null, IJobRunStore? store = null,
        bool expectsAnswer = false) {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentNullException.ThrowIfNull(message);
        if (_command is not null)
            throw new InvalidOperationException("This scope already runs a job; the run of a job needs a scope of its own.");

        _command = command;
        _message = message;
        _store = store;
        JobId = jobId;
        PlannedFor = plannedFor;
        ExpectsAnswer = expectsAnswer;
        if (expectsAnswer) message.Responses = this;
    }

    /// <summary>Keeps the response of the dispatched command; one of a repeated transaction takes the place of the first.</summary>
    public void Answered<TResponse>(TResponse response) {
        if (ExpectsAnswer) Answer = response;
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

/// <summary>Where the run of a job keeps its progress and its state: the job's record.</summary>
internal interface IJobRunStore {
    /// <summary>Keeps a progress report, now or a little later.</summary>
    ValueTask ReportAsync(int? percent, string? text, CancellationToken ct);

    /// <summary>Keeps the job's state, in the handler's transaction when it has one.</summary>
    ValueTask SaveAsync<T>(T state, CancellationToken ct) where T : class;

    /// <summary>Reads the job's state back.</summary>
    ValueTask<T?> LoadAsync<T>(CancellationToken ct) where T : class;
}
