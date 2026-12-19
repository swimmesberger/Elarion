using System.Text.Json.Serialization;

namespace Elarion.Abstractions.Workflows;

/// <summary>
/// Starts and reads the workflow runs of the application (spec 0083). Inject it into a handler or a service; it is scoped,
/// like the unit of work it writes in.
/// </summary>
/// <remarks>
/// <para>
/// A start inside a unit of work (the transaction of a command) writes the run in that transaction: it advances when the
/// command commits, and does not exist when the command rolls back. Outside a unit of work the run is stored when the call
/// returns.
/// </para>
/// <para>
/// A workflow has at most one open run per key and tenant: a start with the key of a run that has not ended adds nothing
/// and answers that run (<see cref="WorkflowStartOutcome.AlreadyRunning"/>), also when two nodes start it at once. Once
/// the run ended, the next start of the key adds a new run.
/// </para>
/// <para>
/// A run belongs to the tenant it was started in, and its steps run in that tenant. Called in a tenant,
/// <see cref="GetAsync"/> and <see cref="FindAsync{TWorkflow}"/> find only that tenant's runs; called in no tenant or in
/// the system scope, every run of the store.
/// </para>
/// <para>
/// Where the host keeps a store per tenant, a run is kept in the store of its tenant, with its job, and the tenant catalog
/// has no workflows: every call is refused in no tenant and in the system scope, with an
/// <see cref="InvalidOperationException"/> that says so, and a tenant's calls see only its own store.
/// </para>
/// </remarks>
/// <example>
/// <code>
/// public sealed class RequestDeploy(IWorkflows workflows) : IHandler&lt;RequestDeploy.Command, Result&lt;Guid&gt;&gt; {
///     public async ValueTask&lt;Result&lt;Guid&gt;&gt; HandleAsync(Command command, CancellationToken ct) {
///         var started = await workflows.StartAsync&lt;SafeDeploy, SafeDeploy.Input&gt;(
///             new SafeDeploy.Input(command.StackId, command.Version), key: $"stack:{command.StackId}", ct);
///         return started.RunId;
///     }
/// }
/// </code>
/// </example>
public interface IWorkflows {
    /// <summary>Starts a run of <typeparamref name="TWorkflow"/> with <paramref name="input"/>, unless a run of the key is open.</summary>
    /// <param name="input">The run's input, stored as JSON with the run.</param>
    /// <param name="key">
    /// The run's key, such as <c>"stack:7"</c>: at most one run of the workflow per key and tenant is open. Not empty, at
    /// most 256 characters.
    /// </param>
    /// <param name="ct">Cancels the start.</param>
    /// <typeparam name="TWorkflow">The workflow, a class with <see cref="WorkflowAttribute"/>.</typeparam>
    /// <typeparam name="TInput">Its input type.</typeparam>
    /// <returns>The id of the new run, or of the open one, and which of the two it is.</returns>
    /// <exception cref="ArgumentException"><paramref name="key"/> is empty or too long.</exception>
    /// <exception cref="InvalidOperationException">
    /// No composed workflow is <typeparamref name="TWorkflow"/>; or the host keeps a store per tenant, and the call is in
    /// no tenant or in the system scope: workflows run only inside a tenant there.
    /// </exception>
    ValueTask<WorkflowStart> StartAsync<TWorkflow, TInput>(TInput input, string key, CancellationToken ct = default)
        where TWorkflow : class, IWorkflow<TInput>
        where TInput : class;

    /// <summary>Reads a run and its steps.</summary>
    /// <param name="runId">The run's id, as <see cref="StartAsync{TWorkflow,TInput}"/> answered it.</param>
    /// <param name="ct">Cancels the read.</param>
    /// <returns>The run, or <see langword="null"/> when the store keeps no run of this id visible in the current tenant.</returns>
    /// <exception cref="InvalidOperationException">
    /// The host keeps a store per tenant, and the call is in no tenant or in the system scope: workflows run only inside a
    /// tenant there.
    /// </exception>
    ValueTask<WorkflowRunInfo?> GetAsync(Guid runId, CancellationToken ct = default);

    /// <summary>Reads the latest run of <typeparamref name="TWorkflow"/> with <paramref name="key"/>: the open one, or the last that ended.</summary>
    /// <param name="key">The run's key.</param>
    /// <param name="ct">Cancels the read.</param>
    /// <typeparam name="TWorkflow">The workflow, a class with <see cref="WorkflowAttribute"/>.</typeparam>
    /// <returns>The run, or <see langword="null"/> when the store keeps none of the key in the current tenant.</returns>
    /// <exception cref="InvalidOperationException">
    /// No composed workflow is <typeparamref name="TWorkflow"/>; or the host keeps a store per tenant, and the call is in
    /// no tenant or in the system scope: workflows run only inside a tenant there.
    /// </exception>
    ValueTask<WorkflowRunInfo?> FindAsync<TWorkflow>(string key, CancellationToken ct = default) where TWorkflow : class;

    /// <summary>
    /// Sends <paramref name="value"/> as <paramref name="signal"/> to the open run of the signal's workflow with
    /// <paramref name="key"/> (spec 0083, FR-020).
    /// </summary>
    /// <remarks>
    /// <para>
    /// Inside a unit of work the signal is written in its transaction: the run gets it when the caller commits, and never
    /// when the caller rolls back. Outside a unit of work it is stored when the call returns. A run that waits is made due
    /// in the same transaction, so it goes on within the worker's start delay; a run that is advancing gets the signal at
    /// its next wait, or is made due again by the end of that advance.
    /// </para>
    /// <para>
    /// The run keeps the signal until a wait for it answers it, and signals of one name are answered in the order they
    /// were sent (FR-019). A key without a run, or whose latest run has ended, keeps nothing: the answer says which.
    /// </para>
    /// </remarks>
    /// <param name="signal">The signal, as its workflow declares it; the workflow is the one that declares it.</param>
    /// <param name="key">The key the run was started with.</param>
    /// <param name="value">The value, stored as JSON with the metadata of the workflow's module, at most 1 MB.</param>
    /// <param name="ct">Cancels the send.</param>
    /// <typeparam name="T">The signal's value type.</typeparam>
    /// <returns>Whether the run got the signal, or why not.</returns>
    /// <exception cref="ArgumentException">The value's JSON is larger than 1 MB.</exception>
    /// <exception cref="InvalidOperationException">
    /// No composed workflow declares <paramref name="signal"/>; or the host keeps a store per tenant, and the call is in no
    /// tenant or in the system scope: workflows run only inside a tenant there.
    /// </exception>
    /// <example>
    /// <code>
    /// await workflows.SignalAsync(SafeDeploy.Approval, $"stack:{stackId}", new Approval(true), ct);
    /// </code>
    /// </example>
    ValueTask<WorkflowSignalOutcome> SignalAsync<T>(Signal<T> signal, string key, T value, CancellationToken ct = default)
        where T : class;

    /// <summary>
    /// Sends <paramref name="value"/> as <paramref name="signal"/> to the run <paramref name="runId"/>, as
    /// <see cref="SignalAsync{T}(Signal{T}, string, T, CancellationToken)"/> does to the open run of a key.
    /// </summary>
    /// <param name="signal">The signal, as the run's workflow declares it.</param>
    /// <param name="runId">The run's id.</param>
    /// <param name="value">The value, stored as JSON with the metadata of the workflow's module, at most 1 MB.</param>
    /// <param name="ct">Cancels the send.</param>
    /// <typeparam name="T">The signal's value type.</typeparam>
    /// <returns>
    /// Whether the run got the signal, or why not: <see cref="WorkflowSignalOutcome.NoSuchRun"/> when the store keeps no
    /// run of this id visible in the current tenant, <see cref="WorkflowSignalOutcome.Finished"/> when it has ended.
    /// </returns>
    /// <exception cref="ArgumentException">
    /// The value's JSON is larger than 1 MB; or the run's workflow does not declare <paramref name="signal"/>.
    /// </exception>
    /// <exception cref="InvalidOperationException">
    /// No composed workflow declares <paramref name="signal"/>; or the host keeps a store per tenant, and the call is in no
    /// tenant or in the system scope.
    /// </exception>
    ValueTask<WorkflowSignalOutcome> SignalAsync<T>(Signal<T> signal, Guid runId, T value, CancellationToken ct = default)
        where T : class;
}

/// <summary>What a signal did (spec 0083, FR-020). Written to JSON by its member name.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<WorkflowSignalOutcome>))]
public enum WorkflowSignalOutcome {
    /// <summary>The open run keeps the signal until a wait for it answers it.</summary>
    Accepted,

    /// <summary>The store keeps no run of the workflow and key, or of the id; nothing was kept.</summary>
    NoSuchRun,

    /// <summary>The latest run of the key, or the run of the id, has ended; nothing was kept.</summary>
    Finished
}

/// <summary>What a start did: the run's id, and whether it added the run or found an open one of the key.</summary>
public sealed record WorkflowStart {
    /// <summary>The id of the new run, or of the run of the key that is open.</summary>
    public required Guid RunId { get; init; }

    /// <summary>Whether the run was added, or an open one of the key was found.</summary>
    public required WorkflowStartOutcome Outcome { get; init; }
}

/// <summary>What a start did. Written to JSON by its member name.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<WorkflowStartOutcome>))]
public enum WorkflowStartOutcome {
    /// <summary>The run was added.</summary>
    Started,

    /// <summary>A run of the workflow and key was open, and the start added nothing.</summary>
    AlreadyRunning
}

/// <summary>Where a workflow run stands. Written to JSON by its member name.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<WorkflowRunState>))]
public enum WorkflowRunState {
    /// <summary>The run has not ended: it waits for its next advance, or a worker advances it.</summary>
    Running,

    /// <summary>The method answered a success.</summary>
    Succeeded,

    /// <summary>
    /// The method answered an error, the run broke a rule of the workflow (a step name asked twice, an answer or a number
    /// of steps over the limit), or its advance failed on every attempt.
    /// </summary>
    Failed,

    /// <summary>Someone cancelled the run.</summary>
    Cancelled
}

/// <summary>Where a step of a run stands. Written to JSON by its member name.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<WorkflowStepState>))]
public enum WorkflowStepState {
    /// <summary>The handler answered a success, which is recorded.</summary>
    Succeeded,

    /// <summary>The handler answered a failure, which is recorded and answered as a failed result.</summary>
    Failed,

    /// <summary>
    /// The step runs as a job (its handler is a <c>[Job]</c>), which has not ended yet; the run waits for it, and its end
    /// records the step's answer (spec 0083, FR-012). A wait for a signal or a delay that has not ended waits too, until
    /// <see cref="WorkflowStepInfo.Until"/> (FR-018, FR-021).
    /// </summary>
    Waiting,

    /// <summary>A wait for a signal whose timeout passed before a signal arrived: it answered nothing (FR-018).</summary>
    TimedOut
}

/// <summary>A workflow run as <see cref="IWorkflows"/> reads it.</summary>
public sealed record WorkflowRunInfo {
    /// <summary>The run's id: the id of the job that advances it.</summary>
    public required Guid Id { get; init; }

    /// <summary>The workflow's name the run was stored under: its current name, or a former one.</summary>
    public required string Workflow { get; init; }

    /// <summary>The key the run was started with.</summary>
    public required string Key { get; init; }

    /// <summary>Where the run stands.</summary>
    public required WorkflowRunState State { get; init; }

    /// <summary>
    /// Whether the run was cancelled, or failed, while an undo it should have run did not complete. Always
    /// <see langword="false"/> while undo is not shipped.
    /// </summary>
    public bool UndoIncomplete { get; init; }

    /// <summary>
    /// The error the run ended with, or the error of the advance that failed last while it runs; <see langword="null"/> when
    /// none failed.
    /// </summary>
    public AppError? Error { get; init; }

    /// <summary>How often a worker started an advance of the run.</summary>
    public required int Advances { get; init; }

    /// <summary>When the run was started; the same in every advance.</summary>
    public required DateTimeOffset StartedAt { get; init; }

    /// <summary>When the run ended; <see langword="null"/> while it runs.</summary>
    public DateTimeOffset? EndedAt { get; init; }

    /// <summary>The steps the run recorded, in the order they ran.</summary>
    public required IReadOnlyList<WorkflowStepInfo> Steps { get; init; }
}

/// <summary>A recorded step of a workflow run.</summary>
public sealed record WorkflowStepInfo {
    /// <summary>The step's name.</summary>
    public required string Name { get; init; }

    /// <summary>The step's place in the run, from 1.</summary>
    public required int Position { get; init; }

    /// <summary>Where the step stands.</summary>
    public required WorkflowStepState State { get; init; }

    /// <summary>
    /// The step's id: what its handler reads as <c>IJobContext.JobId</c>, the same in every attempt. A step that runs as
    /// a job runs as the job of this id.
    /// </summary>
    public required Guid StepId { get; init; }

    /// <summary>When the step's answer was recorded; for a <see cref="WorkflowStepState.Waiting"/> step, when it began to wait.</summary>
    public required DateTimeOffset EndedAt { get; init; }

    /// <summary>
    /// The deadline of a wait for a signal or of a delay, recorded when the method first reached it;
    /// <see langword="null"/> for a step. The record's name tells the kind: <c>@signal:approval#1</c>, <c>@delay#1</c>.
    /// </summary>
    public DateTimeOffset? Until { get; init; }

    /// <summary>
    /// The recorded answer as JSON, the signal's value for a wait that got one; <see langword="null"/> for a failed step, a
    /// wait that timed out and a delay.
    /// </summary>
    public string? Answer { get; init; }

    /// <summary>The recorded error of a failed step; <see langword="null"/> for a success.</summary>
    public AppError? Error { get; init; }
}
