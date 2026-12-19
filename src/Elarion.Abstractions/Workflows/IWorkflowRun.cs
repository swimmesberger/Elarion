namespace Elarion.Abstractions.Workflows;

/// <summary>
/// One workflow run as its method sees it during an advance (spec 0083): the steps it sends, the key it was started
/// with, and the time it started.
/// </summary>
/// <remarks>
/// <para>
/// <b>A step is found by its name.</b> When the run has a record of a step of that name, <see cref="StepAsync{TRequest,TResponse}(string, TRequest)"/>
/// answers the recorded answer and sends nothing. Otherwise the handler runs through its whole pipeline, its answer is
/// recorded, and the advance goes on to the method's next step at once. A name is asked for once per run: a second step of
/// one name fails the run with an error that names it (<see cref="WorkflowErrors.StepRepeated"/>).
/// </para>
/// <para>
/// <b>When the record commits.</b> The record of a command whose handler runs in the command transaction is written in
/// that transaction, so the step's data and its record commit together or not at all, and a crash never runs such a step
/// twice. A query, and a command whose handler declares <c>[NoTransaction]</c>, is recorded once it answered: a crash in
/// between runs it again, with the same step id in every attempt, which the handler reads as
/// <c>IJobContext.JobId</c> and uses as its idempotency key towards another system.
/// </para>
/// <para>
/// <b>Failure is a value.</b> A failed result that trying again cannot change, such as a validation error or a business
/// rule, is recorded and answered as it is, and the method decides with an <c>if</c> what follows. An internal error, a
/// conflict of concurrent work or an exception of the handler is tried again by the retry rules of the run's job: the
/// advance ends, and a later one replays the method and sends the step again. On the last attempt it is recorded and
/// answered as a failed result too, never thrown.
/// </para>
/// <para>
/// <b>Limits.</b> A recorded answer has at most <see cref="MaxAnswerBytes"/> bytes of JSON; a larger one fails the run
/// with an error that names the step, the size and the limit, and the step's transaction rolls back. A run has at most
/// <see cref="MaxSteps"/> steps; the next one fails the run, and the step number <see cref="StepWarning"/> is logged as a
/// warning. A larger result goes into blob storage, and the step answers its reference.
/// </para>
/// <para>
/// The run is the method's only way out: do not keep it beyond the method, and await each step before the next, since a
/// run sends one step at a time.
/// </para>
/// </remarks>
public interface IWorkflowRun {
    /// <summary>The most steps a run has: the step after it fails the run (<see cref="WorkflowErrors.TooManySteps"/>).</summary>
    const int MaxSteps = 1000;

    /// <summary>The step number at which a run logs a warning that it comes close to <see cref="MaxSteps"/>.</summary>
    const int StepWarning = 500;

    /// <summary>
    /// The largest recorded answer, in bytes of its JSON as UTF-8 (1 MB): a larger one fails the run
    /// (<see cref="WorkflowErrors.AnswerTooLarge"/>).
    /// </summary>
    const int MaxAnswerBytes = 1024 * 1024;

    /// <summary>The longest step name, in characters.</summary>
    const int MaxStepNameLength = 128;

    /// <summary>The run's id: the id of the job that advances it, the same in every advance.</summary>
    Guid RunId { get; }

    /// <summary>The key the run was started with, such as <c>"stack:7"</c>.</summary>
    string Key { get; }

    /// <summary>
    /// When the run was started, on the application's clock: the same in every advance, so a decision on the time gives the
    /// same answer on a replay.
    /// </summary>
    DateTimeOffset StartedAt { get; }

    /// <summary>
    /// Sends <paramref name="request"/> to its handler as the step <paramref name="name"/>, through the handler's whole
    /// pipeline, and answers its result; or answers the step's recorded answer when the run has done it.
    /// </summary>
    /// <param name="name">
    /// The step's name, unique in the run and stable across deployments: a step is found by it. At most
    /// <see cref="MaxStepNameLength"/> characters.
    /// </param>
    /// <param name="request">The command or query; its handler is resolved from the advance's scope.</param>
    /// <typeparam name="TRequest">The request type.</typeparam>
    /// <typeparam name="TResponse">
    /// The success value of the handler's <c>Result&lt;T&gt;</c>, recorded as JSON with the metadata of the handler's
    /// module; <see cref="Results.Unit"/> for a handler that answers <see cref="Result"/>.
    /// </typeparam>
    /// <returns>The handler's result, or the recorded one.</returns>
    /// <exception cref="ArgumentException"><paramref name="name"/> is empty or too long.</exception>
    /// <exception cref="InvalidOperationException">Another step of the run has not ended: steps run one after the other.</exception>
    ValueTask<Result<TResponse>> StepAsync<TRequest, TResponse>(string name, TRequest request) where TRequest : notnull;

    /// <summary>
    /// Fully inferred <see cref="StepAsync{TRequest,TResponse}(string, TRequest)"/> for a request that implements
    /// <see cref="IRequest{TSelf,TResponse}"/>: <c>await run.StepAsync("backup", new BackUpStack.Command { … })</c>.
    /// </summary>
    /// <param name="name">The step's name, unique in the run.</param>
    /// <param name="request">The command or query.</param>
    /// <typeparam name="TRequest">The request type (inferred).</typeparam>
    /// <typeparam name="TResponse">The success value type (inferred from the marker).</typeparam>
    /// <returns>The handler's result, or the recorded one.</returns>
    ValueTask<Result<TResponse>> StepAsync<TRequest, TResponse>(string name, IRequest<TRequest, TResponse> request)
        where TRequest : notnull, IRequest<TRequest, TResponse> {
        return StepAsync<TRequest, TResponse>(name, (TRequest)request);
    }
}
