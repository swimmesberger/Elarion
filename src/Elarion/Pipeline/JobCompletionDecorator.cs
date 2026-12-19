using Elarion.Abstractions;
using Elarion.Abstractions.Jobs;
using Elarion.Jobs;

namespace Elarion.Pipeline;

/// <summary>
/// The completion stage of a job (ADR-0221): after the handler of the job a worker dispatched succeeded, it marks the
/// job done in the handler's own transaction, so the job's database work and its end commit together and take effect
/// once.
/// </summary>
/// <remarks>
/// <para>
/// The generator attaches it to a <see cref="JobAttribute"/> handler that runs in a transaction, directly inside
/// <see cref="TransactionDecorator{TRequest,TResponse}"/>: a transaction the database aborted and that runs again
/// (ADR-0147) runs this stage again too. It acts only when the request is the very command instance the worker
/// dispatched in this scope; a call of the handler by a user, and a <c>[Job]</c> command the job's handler sends in
/// process, its own type included, pass through, so a job never completes itself early. Without a running job it costs
/// one check.
/// </para>
/// <para>
/// The update is guarded by the job's id, its worker and its attempt. When no row matches, another worker took the job
/// over: the stage throws <see cref="JobTakenOverException"/>, the transaction rolls back, and the late run changes
/// nothing. A failed result passes through without an update; the worker writes the failed end in a transaction of its
/// own. A <c>[NoTransaction]</c> job has no such stage: its end is written after its handler returned.
/// </para>
/// </remarks>
/// <typeparam name="TRequest">The command type.</typeparam>
/// <typeparam name="TResponse">The response type.</typeparam>
public sealed class JobCompletionDecorator<TRequest, TResponse> : IHandler<TRequest, TResponse> {
    private readonly IHandler<TRequest, TResponse> _inner;
    private readonly JobRun? _run;

    /// <summary>Creates the stage.</summary>
    /// <param name="inner">The rest of the pipeline.</param>
    /// <param name="jobContext">
    /// The scope's job context. The framework's own carries the run a worker started; any other (a test's replacement)
    /// leaves the stage inert.
    /// </param>
    public JobCompletionDecorator(IHandler<TRequest, TResponse> inner, IJobContext? jobContext) {
        ArgumentNullException.ThrowIfNull(inner);
        _inner = inner;
        _run = jobContext as JobRun;
    }

    /// <inheritdoc />
    public ValueTask<TResponse> HandleAsync(TRequest request, CancellationToken ct) {
        // The common case, a call that is not the dispatched job, returns the inner task itself: no state machine.
        return _run is { } run && run.IsDispatched(request)
            ? CompleteAsync(run, request, ct)
            : _inner.HandleAsync(request, ct);
    }

    private async ValueTask<TResponse> CompleteAsync(JobRun run, TRequest request, CancellationToken ct) {
        run.StartTransactionRun();
        var response = await _inner.HandleAsync(request, ct).ConfigureAwait(false);
        // Completed exactly when the transaction stage commits: on a successful result. Once the handler succeeded the job
        // is logically done, as for that commit: a cancellation that arrives now must not throw away completed work, so
        // the update runs uncancellable.
        if (ResultInspection.IsSuccess(response)) {
            // A job that is a workflow step keeps its answer in the same update (spec 0083, FR-012).
            if (run.ExpectsAnswer) run.Answered(response);
            await run.CompleteAsync(CancellationToken.None).ConfigureAwait(false);
        }

        return response;
    }
}
