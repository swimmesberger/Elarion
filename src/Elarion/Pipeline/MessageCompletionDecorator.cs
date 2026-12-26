using Elarion.Abstractions;
using Elarion.Abstractions.Queues;
using Elarion.Queues;

namespace Elarion.Pipeline;

/// <summary>
/// The completion stage of a queue (ADR-0275): after the handler a queue dispatched succeeded, it ends the messages in the
/// handler's own transaction, so the effect and the end commit together.
/// </summary>
/// <remarks>
/// It sits directly inside <see cref="TransactionDecorator{TRequest,TResponse}"/>, so a repeated run of the transaction
/// (ADR-0147) repeats it, and acts only on the very instance the queue dispatched.
/// </remarks>
/// <typeparam name="TRequest">The message, a batch of it, or the command of a layer.</typeparam>
/// <typeparam name="TResponse">The response type.</typeparam>
/// <param name="inner">The rest of the pipeline.</param>
/// <param name="context">The scope's context; any but the framework's own, such as a test's, leaves the stage inert.</param>
public sealed class MessageCompletionDecorator<TRequest, TResponse>(
    IHandler<TRequest, TResponse> inner, IMessageContext? context) : IHandler<TRequest, TResponse> {
    private readonly MessageRun? _run = context as MessageRun;

    /// <inheritdoc />
    public ValueTask<TResponse> HandleAsync(TRequest request, CancellationToken ct) {
        return _run is { } run && run.IsDispatched(request) ? CompleteAsync(run, request, ct) : inner.HandleAsync(request, ct);
    }

    private async ValueTask<TResponse> CompleteAsync(MessageRun run, TRequest request, CancellationToken ct) {
        run.StartTransactionRun();
        var response = await inner.HandleAsync(request, ct).ConfigureAwait(false);
        // Uncancellable, as the commit that follows: a cancellation that arrives now must not throw away finished work.
        if (ResultInspection.IsSuccess(response)) {
            run.Responses?.Answered(response);
            await run.CompleteAsync(CancellationToken.None).ConfigureAwait(false);
        }


        return response;
    }
}
