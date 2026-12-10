using Elarion.Abstractions;
using Elarion.Abstractions.Modules;
using Elarion.Abstractions.Pipeline;
using Elarion.Modules;

namespace Elarion.Pipeline;

/// <summary>
/// Runs a stream handler as the code of its module (<see cref="ModuleCode"/>, ADR-0172), so the statements of the scoped
/// SQL session take on the database role of the handler's module while the host enforces module boundaries: its startup,
/// and every step of the sequence it returns, which runs on each <see cref="IAsyncEnumerator{T}.MoveNextAsync"/> long
/// after startup has returned. The stream generator attaches it just inside observability, around every other stage,
/// when the host tracks module code (<see cref="ModuleCodeTracking"/>), as <see cref="ModuleCodeDecorator{TRequest,TResponse}"/>
/// is attached to a unary handler.
/// </summary>
/// <remarks>
/// Startup runs without an <c>async</c> state machine of its own: the value is set before the inner stages start, so every
/// continuation of them carries it, and the caller's code after the call runs as the caller again. The accepted sequence is
/// wrapped in <see cref="ModuleCodeAsyncEnumerable{T}"/>, which enters the module code around each step and leaves it
/// before the transport sees the item.
/// </remarks>
/// <typeparam name="TRequest">The request type.</typeparam>
/// <typeparam name="TItem">The item type.</typeparam>
/// <param name="inner">The stream handler, or the next decorator.</param>
/// <param name="metadata">The stream handler's metadata, whose type is the module code.</param>
public sealed class StreamModuleCodeDecorator<TRequest, TItem>(
    IStreamHandler<TRequest, TItem> inner,
    StreamHandlerMetadata metadata) : IStreamHandler<TRequest, TItem> {
    /// <inheritdoc />
    public ValueTask<Result<IAsyncEnumerable<TItem>>> HandleAsync(TRequest request, CancellationToken ct) {
        ValueTask<Result<IAsyncEnumerable<TItem>>> started;
        using (ModuleCode.Enter(metadata.HandlerType)) {
            started = inner.HandleAsync(request, ct);
        }

        return started.IsCompletedSuccessfully
            ? ValueTask.FromResult(AsModuleCode(started.Result))
            : AwaitStartedAsync(started);
    }

    private async ValueTask<Result<IAsyncEnumerable<TItem>>> AwaitStartedAsync(
        ValueTask<Result<IAsyncEnumerable<TItem>>> started) {
        return AsModuleCode(await started.ConfigureAwait(false));
    }

    // Only an accepted stream has a sequence to read as the module; a refused one passes through as it is.
    private Result<IAsyncEnumerable<TItem>> AsModuleCode(Result<IAsyncEnumerable<TItem>> started) {
        return started.IsSuccess && started.Value is { } items
            ? Result<IAsyncEnumerable<TItem>>.Success(new ModuleCodeAsyncEnumerable<TItem>(items, metadata.HandlerType))
            : started;
    }
}
