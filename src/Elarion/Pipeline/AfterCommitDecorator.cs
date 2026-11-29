using System.Runtime.CompilerServices;
using Elarion.Abstractions;
using Elarion.Abstractions.Pipeline;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Elarion.Pipeline;

/// <summary>
/// Runs the work enqueued on <see cref="IAfterCommit"/> once the outermost handler of the scope returned a successful
/// result (ADR-0123).
/// </summary>
/// <remarks>
/// <para>
/// Auto-attached by the handler generator to every scoped handler, just inside the observability decorator and so
/// outside every unit-of-work owner (the transaction, idempotency and preview decorators): when the outermost handler
/// returns, everything inside it has committed. A handler dispatched while another handler of the same scope runs
/// joins that handler's queue; when it fails or throws, the work it enqueued is discarded, like its writes are rolled
/// back to their savepoint.
/// </para>
/// <para>
/// The work runs in enqueue order, with the host's stopping token, after the queue is closed (a handler the work
/// dispatches opens its own). An exception in one item is logged, and the next item runs; the response is unchanged.
/// A response that is not an <see cref="IResultLike"/> counts as a failure, as it does for the transaction decorator.
/// </para>
/// </remarks>
public sealed class AfterCommitDecorator<TRequest, TResponse>(
    IHandler<TRequest, TResponse> inner,
    AfterCommitWork work,
    HandlerMetadata handler,
    ILoggerFactory? loggerFactory = null,
    IHostApplicationLifetime? lifetime = null
) : IHandler<TRequest, TResponse> {
    private static readonly Action<ILogger, string, Exception?> LogWorkFailed = LoggerMessage.Define<string>(
        LogLevel.Error, new EventId(1, "AfterCommitWorkFailed"),
        "After-commit work of handler {Handler} failed; the handler's answer is unchanged.");

    private static readonly Action<ILogger, string, int, Exception?> LogWorkStopped = LoggerMessage.Define<string, int>(
        LogLevel.Warning, new EventId(2, "AfterCommitWorkStopped"),
        "The host is stopping: {Remaining} after-commit work item(s) of handler {Handler} did not run.");

    /// <inheritdoc />
    public ValueTask<TResponse> HandleAsync(TRequest request, CancellationToken ct) {
        return work.OwnFrame() is { } running
            ? HandleNestedAsync(running, request, ct)
            : HandleOutermostAsync(request, ct);
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    private async ValueTask<TResponse> HandleNestedAsync(AfterCommitWork.Frame running, TRequest request,
        CancellationToken ct) {
        var mark = running.Count;
        try {
            var response = await inner.HandleAsync(request, ct).ConfigureAwait(false);
            if (!ResultInspection.IsSuccess(response))
                running.TruncateTo(mark);

            return response;
        }
        catch {
            running.TruncateTo(mark);
            throw;
        }
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    private async ValueTask<TResponse> HandleOutermostAsync(TRequest request, CancellationToken ct) {
        var previous = work.Open(out var frame);
        TResponse response;
        try {
            response = await inner.HandleAsync(request, ct).ConfigureAwait(false);
        }
        finally {
            // Close the queue before the work runs: a handler the work dispatches is the outermost of its own run.
            AfterCommitWork.Restore(previous);
        }

        var queued = frame.Take();
        if (queued is null || !ResultInspection.IsSuccess(response))
            return response;

        await RunAsync(queued).ConfigureAwait(false);
        return response;
    }

    private async ValueTask RunAsync(List<Func<CancellationToken, ValueTask>> queued) {
        var stopping = lifetime?.ApplicationStopping ?? CancellationToken.None;
        for (var i = 0; i < queued.Count; i++) {
            if (stopping.IsCancellationRequested) {
                LogWorkStopped(Logger, handler.HandlerType.Name, queued.Count - i, null);
                return;
            }

            try {
                await queued[i](stopping).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stopping.IsCancellationRequested) {
                LogWorkStopped(Logger, handler.HandlerType.Name, queued.Count - i, null);
                return;
            }
            catch (Exception exception) {
                LogWorkFailed(Logger, handler.HandlerType.Name, exception);
            }
        }
    }

    private ILogger Logger =>
        (ILogger?)loggerFactory?.CreateLogger("Elarion.Pipeline.AfterCommitDecorator") ?? NullLogger.Instance;
}
