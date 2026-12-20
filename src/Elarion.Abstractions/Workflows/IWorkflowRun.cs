using System.Runtime.CompilerServices;
using Elarion.Abstractions.Results;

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
    /// <see cref="MaxStepNameLength"/> characters, and not starting with <c>'@'</c>, which marks the records of waits,
    /// delays and undos.
    /// </param>
    /// <param name="request">The command or query; its handler is resolved from the advance's scope.</param>
    /// <typeparam name="TRequest">The request type.</typeparam>
    /// <typeparam name="TResponse">
    /// The success value of the handler's <c>Result&lt;T&gt;</c>, recorded as JSON with the metadata of the handler's
    /// module; <see cref="Results.Unit"/> for a handler that answers <see cref="Result"/>.
    /// </typeparam>
    /// <returns>The handler's result, or the recorded one.</returns>
    /// <exception cref="ArgumentException"><paramref name="name"/> is empty, too long or starts with <c>'@'</c>.</exception>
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

    /// <summary>
    /// The step of a command that answers nothing: a plain <see cref="ICommand"/>, handled by an
    /// <see cref="IHandler{T}"/> that answers <see cref="Result"/>. <c>await run.StepAsync("remind", new SendReminder.Command(id))</c>
    /// needs no type arguments and no response type on the command. The step runs, is recorded and replays as
    /// <see cref="StepAsync{TRequest,TResponse}(string, TRequest)"/> of <see cref="Unit"/> does: the same record, so a run
    /// recorded by either form replays under the other.
    /// </summary>
    /// <remarks>
    /// A command that declares its response with <see cref="IRequest{TSelf,TResponse}"/> (<c>ICommand&lt;TSelf, TResponse&gt;</c>)
    /// takes the overload of that marker, which answers its value: this one has the lower priority.
    /// </remarks>
    /// <param name="name">The step's name, unique in the run.</param>
    /// <param name="command">The command; its handler is resolved from the advance's scope.</param>
    /// <typeparam name="TCommand">The command type (inferred).</typeparam>
    /// <returns>The handler's result, or the recorded one.</returns>
    /// <exception cref="ArgumentException"><paramref name="name"/> is empty, too long or starts with <c>'@'</c>.</exception>
    /// <exception cref="InvalidOperationException">Another step of the run has not ended: steps run one after the other.</exception>
    [OverloadResolutionPriority(-1)]
    ValueTask<Result> StepAsync<TCommand>(string name, TCommand command) where TCommand : notnull, ICommand {
        return Plain(StepAsync<TCommand, Unit>(name, command));
    }

    /// <summary>
    /// <see cref="StepAsync{TRequest,TResponse}(string, TRequest)"/> with the step's <b>undo</b> (spec 0083, FR-025): the
    /// command that takes the step back when the run ends with an error, or is cancelled with undo.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>When the undos run.</b> When the method returns an error, the undos of the steps it asked for with an undo run as
    /// steps of their own, the last step's first, once each (FR-026): of the steps that succeeded, with their answer, and of
    /// the steps that failed, with <see langword="default"/>, since a failed step may still have done part of its work. An
    /// undo whose handler is a <c>[Job]</c> runs as that job. An undo that fails for good stops the undos that remain, and
    /// the run ends as failed with <see cref="WorkflowRunInfo.UndoIncomplete"/> (FR-027). An exception of the method is a
    /// bug: the advance is tried again and no undo runs (FR-029); so does a broken rule of workflows, which fails the run.
    /// </para>
    /// <para>
    /// <b>How an undo is made.</b> <paramref name="undo"/> is called when the undo runs, not when the step runs, and again on
    /// every advance that replays the undos, with the step's recorded answer: make the command from that answer and from
    /// what the method has, never from a clock. Nothing of the command is stored, so its type needs no JSON metadata
    /// beyond its handler's own; the undo is recorded as <c>@undo:{name}</c>, with its answer, as a step is.
    /// </para>
    /// </remarks>
    /// <param name="name">The step's name, unique in the run.</param>
    /// <param name="request">The command or query; its handler is resolved from the advance's scope.</param>
    /// <param name="undo">
    /// Makes the undo command from the step's answer, which is <see langword="default"/> for a step that failed.
    /// </param>
    /// <typeparam name="TRequest">The request type.</typeparam>
    /// <typeparam name="TResponse">The success value of the step's handler.</typeparam>
    /// <typeparam name="TUndo">The undo command's type.</typeparam>
    /// <typeparam name="TUndoResponse">The success value of the undo's handler; <see cref="Results.Unit"/> for one that answers <see cref="Result"/>.</typeparam>
    /// <returns>The handler's result, or the recorded one.</returns>
    /// <exception cref="ArgumentException"><paramref name="name"/> is empty, too long or starts with <c>'@'</c>.</exception>
    /// <exception cref="InvalidOperationException">Another step of the run has not ended: steps run one after the other.</exception>
    ValueTask<Result<TResponse>> StepAsync<TRequest, TResponse, TUndo, TUndoResponse>(string name, TRequest request,
        Func<TResponse?, TUndo> undo)
        where TRequest : notnull
        where TUndo : notnull;

    /// <summary>
    /// Fully inferred <see cref="StepAsync{TRequest,TResponse,TUndo,TUndoResponse}(string, TRequest, Func{TResponse, TUndo})"/>
    /// for a request and an undo that implement <see cref="IRequest{TSelf,TResponse}"/>:
    /// <c>await run.StepAsync("deploy", new DeployStack.Command { … }, undo: _ =&gt; new RestoreStack.Command { … })</c>.
    /// </summary>
    /// <param name="name">The step's name, unique in the run.</param>
    /// <param name="request">The command or query.</param>
    /// <param name="undo">Makes the undo command from the step's answer, <see langword="default"/> for a step that failed.</param>
    /// <typeparam name="TRequest">The request type (inferred).</typeparam>
    /// <typeparam name="TResponse">The success value type (inferred from the marker).</typeparam>
    /// <typeparam name="TUndo">The undo command's type (inferred from what <paramref name="undo"/> returns).</typeparam>
    /// <typeparam name="TUndoResponse">The success value of the undo's handler (inferred from its marker).</typeparam>
    /// <returns>The handler's result, or the recorded one.</returns>
    ValueTask<Result<TResponse>> StepAsync<TRequest, TResponse, TUndo, TUndoResponse>(string name,
        IRequest<TRequest, TResponse> request, Func<TResponse?, IRequest<TUndo, TUndoResponse>> undo)
        where TRequest : notnull, IRequest<TRequest, TResponse>
        where TUndo : notnull, IRequest<TUndo, TUndoResponse> {
        ArgumentNullException.ThrowIfNull(undo);
        return StepAsync<TRequest, TResponse, TUndo, TUndoResponse>(name, (TRequest)request, answer => (TUndo)undo(answer));
    }

    /// <summary>
    /// The step of a request that declares its response, with an undo that is a command answering nothing (a plain
    /// <see cref="ICommand"/>): <c>await run.StepAsync("deploy", new DeployStack.Command { … }, undo: _ =&gt; new RestoreStack.Command { … })</c>.
    /// The undo runs as in <see cref="StepAsync{TRequest,TResponse,TUndo,TUndoResponse}(string, TRequest, Func{TResponse, TUndo})"/>
    /// of <see cref="Unit"/>, with the same records.
    /// </summary>
    /// <param name="name">The step's name, unique in the run.</param>
    /// <param name="request">The command or query.</param>
    /// <param name="undo">Makes the undo command from the step's answer, <see langword="default"/> for a step that failed.</param>
    /// <typeparam name="TRequest">The request type (inferred).</typeparam>
    /// <typeparam name="TResponse">The success value type (inferred from the marker).</typeparam>
    /// <typeparam name="TUndo">The undo command's type (inferred from what <paramref name="undo"/> returns).</typeparam>
    /// <returns>The handler's result, or the recorded one.</returns>
    [OverloadResolutionPriority(-1)]
    ValueTask<Result<TResponse>> StepAsync<TRequest, TResponse, TUndo>(string name, IRequest<TRequest, TResponse> request,
        Func<TResponse?, TUndo> undo)
        where TRequest : notnull, IRequest<TRequest, TResponse>
        where TUndo : notnull, ICommand {
        return StepAsync<TRequest, TResponse, TUndo, Unit>(name, (TRequest)request, undo);
    }

    /// <summary>
    /// The step of a command that answers nothing (a plain <see cref="ICommand"/>), with an undo whose request declares its
    /// response (<see cref="IRequest{TSelf,TResponse}"/>). A plain step has no answer to make the undo from: the undo is
    /// made from the method's own values, <c>undo: _ =&gt; new ReleaseSeat.Command(input.SeatId)</c>.
    /// </summary>
    /// <param name="name">The step's name, unique in the run.</param>
    /// <param name="command">The command.</param>
    /// <param name="undo">Makes the undo command; its argument carries nothing.</param>
    /// <typeparam name="TCommand">The command type (inferred).</typeparam>
    /// <typeparam name="TUndo">The undo command's type (inferred from what <paramref name="undo"/> returns).</typeparam>
    /// <typeparam name="TUndoResponse">The success value of the undo's handler (inferred from its marker).</typeparam>
    /// <returns>The handler's result, or the recorded one.</returns>
    [OverloadResolutionPriority(-1)]
    ValueTask<Result> StepAsync<TCommand, TUndo, TUndoResponse>(string name, TCommand command,
        Func<Unit, IRequest<TUndo, TUndoResponse>> undo)
        where TCommand : notnull, ICommand
        where TUndo : notnull, IRequest<TUndo, TUndoResponse> {
        ArgumentNullException.ThrowIfNull(undo);
        return Plain(StepAsync<TCommand, Unit, TUndo, TUndoResponse>(name, command, answer => (TUndo)undo(answer)));
    }

    /// <summary>
    /// The step of a command that answers nothing, with an undo that answers nothing too (both plain
    /// <see cref="ICommand"/>s): <c>await run.StepAsync("reserve", new ReserveSeat.Command(id), undo: _ =&gt; new ReleaseSeat.Command(id))</c>.
    /// A plain step has no answer to make the undo from: the undo is made from the method's own values.
    /// </summary>
    /// <param name="name">The step's name, unique in the run.</param>
    /// <param name="command">The command.</param>
    /// <param name="undo">Makes the undo command; its argument carries nothing.</param>
    /// <typeparam name="TCommand">The command type (inferred).</typeparam>
    /// <typeparam name="TUndo">The undo command's type (inferred from what <paramref name="undo"/> returns).</typeparam>
    /// <returns>The handler's result, or the recorded one.</returns>
    // Below the overload of an undo that declares its response, which a plain undo cannot take: an undo that declares
    // one goes there, and its handler is found by that response.
    [OverloadResolutionPriority(-2)]
    ValueTask<Result> StepAsync<TCommand, TUndo>(string name, TCommand command, Func<Unit, TUndo> undo)
        where TCommand : notnull, ICommand
        where TUndo : notnull, ICommand {
        return Plain(StepAsync<TCommand, Unit, TUndo, Unit>(name, command, undo));
    }

    /// <summary>
    /// Waits for <paramref name="signal"/> and answers its value, or <see langword="null"/> when
    /// <paramref name="timeout"/> passed first (spec 0083, FR-018). The run does not fail by itself when the time passes:
    /// the method decides what follows.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A signal sent to the run before it waits is kept, and the next wait for it answers the oldest one at once (FR-019).
    /// Otherwise the advance ends where the method stands, and the run waits as a job that is not due before the timeout:
    /// it holds no thread, no memory and no place in a queue's limit (FR-022). The signal makes it due, in the transaction
    /// that sends it; the timeout makes it due at its time.
    /// </para>
    /// <para>
    /// A wait is a record of the run, as a step is: its answer, or that it timed out, is recorded once, and the deadline
    /// is recorded when the method first reaches it, on the application's clock, so a replay waits for the same instant. A
    /// wait is found by its signal and its place among the waits for that signal: the record of the second wait for
    /// <c>approval</c> is <c>@signal:approval#2</c>.
    /// </para>
    /// </remarks>
    /// <param name="signal">The signal, declared as a <c>static readonly</c> field of this workflow.</param>
    /// <param name="timeout">
    /// How long the run waits, from the first time the method reaches the wait: required, there is no default.
    /// <see cref="TimeSpan.Zero"/> answers a signal that was sent already, or nothing; a time beyond the year 9998 waits
    /// for the signal alone.
    /// </param>
    /// <typeparam name="T">The signal's value type.</typeparam>
    /// <returns>The signal's value, or <see langword="null"/> when the timeout passed.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="timeout"/> is negative.</exception>
    /// <exception cref="InvalidOperationException">Another step of the run has not ended: steps run one after the other.</exception>
    ValueTask<T?> WaitAsync<T>(Signal<T> signal, TimeSpan timeout) where T : class;

    /// <summary>
    /// Lets the run go on once <paramref name="delay"/> passed, from the first time the method reaches the delay (spec
    /// 0083, FR-021). The deadline is recorded then, on the application's clock, so a replay, a restart of every node or
    /// a deployment waits for the same instant.
    /// </summary>
    /// <remarks>
    /// The advance ends where the method stands, and the run waits as a job that is due at the deadline, holding no
    /// memory and no place in a queue's limit (FR-022). A delay of zero goes on at once. Delays are found by their place
    /// among the delays of the run: <c>@delay#1</c>, <c>@delay#2</c>.
    /// </remarks>
    /// <param name="delay">How long the run waits; zero goes on at once.</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="delay"/> is negative.</exception>
    /// <exception cref="InvalidOperationException">Another step of the run has not ended: steps run one after the other.</exception>
    ValueTask DelayAsync(TimeSpan delay);

    /// <summary>
    /// Lets the run go on at <paramref name="until"/> (spec 0083, FR-021); a time that has passed goes on at once. The
    /// time is recorded the first time the method reaches the delay, and a replay waits for the recorded time.
    /// </summary>
    /// <remarks>
    /// Compute the time from what a replay gets alike, the input, the answers of steps or <see cref="StartedAt"/>, never
    /// from a clock: <c>run.DelayUntilAsync(run.StartedAt.Date.AddDays(1).AddHours(8))</c>.
    /// </remarks>
    /// <param name="until">When the run goes on.</param>
    /// <exception cref="InvalidOperationException">Another step of the run has not ended: steps run one after the other.</exception>
    ValueTask DelayUntilAsync(DateTimeOffset until);

    // The answer of a step of Unit as the Result its handler answered: completed at once on a replay, so no state machine.
    private static ValueTask<Result> Plain(ValueTask<Result<Unit>> step) {
        return step.IsCompletedSuccessfully ? new ValueTask<Result>(Of(step.Result)) : Awaited(step);

        static async ValueTask<Result> Awaited(ValueTask<Result<Unit>> step) {
            return Of(await step.ConfigureAwait(false));
        }

        static Result Of(Result<Unit> result) {
            return result.IsSuccess ? Result.Success() : Result.Failure(result.Error);
        }
    }
}
