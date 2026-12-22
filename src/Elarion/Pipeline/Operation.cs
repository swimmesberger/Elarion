using Elarion.Abstractions;

namespace Elarion.Pipeline;

/// <summary>
/// The way in to an operation as the generator registers it (ADR-0246): the operation's pipeline built a second time,
/// with the check of who may call in the authorization stage, behind <see cref="IOperation{TRequest, TResponse}"/>.
/// </summary>
/// <remarks>
/// <para>
/// The pipeline it wraps is the whole chain, tracing and the audit outcome observer included, so a call it refuses is
/// seen as one the handler's pipeline refuses (ADR-0146). It adds no stage and allocates nothing per call: one object
/// per resolution, the price of a type that says what a transport must resolve.
/// </para>
/// <para>
/// It adds no check of its own: whatever it wraps is the way in, so a registration written by hand that wraps a handler,
/// or any chain without the check of who may call, lets every caller in. It is not a way to give a handler a way in: a
/// handler a transport must reach is written as an <c>[Operation]</c>, and the generated code builds its pipeline.
/// </para>
/// </remarks>
/// <typeparam name="TRequest">The request type.</typeparam>
/// <typeparam name="TResponse">The response type.</typeparam>
/// <param name="pipeline">The operation's pipeline built as the way in.</param>
public sealed class Operation<TRequest, TResponse>(IHandler<TRequest, TResponse> pipeline)
    : IOperation<TRequest, TResponse> {
    /// <inheritdoc />
    public ValueTask<TResponse> HandleAsync(TRequest request, CancellationToken ct) {
        return pipeline.HandleAsync(request, ct);
    }
}

/// <summary>
/// The way in to a stream operation as the generator registers it (ADR-0246): the stream operation's pipeline built a
/// second time, with the check of who may call in the authorization stage, behind
/// <see cref="IStreamOperation{TRequest, TItem}"/>.
/// </summary>
/// <remarks>Whatever it wraps is the way in, as with <see cref="Operation{TRequest, TResponse}"/>.</remarks>
/// <typeparam name="TRequest">The request type.</typeparam>
/// <typeparam name="TItem">The item type.</typeparam>
/// <param name="pipeline">The stream operation's pipeline built as the way in.</param>
public sealed class StreamOperation<TRequest, TItem>(IStreamHandler<TRequest, TItem> pipeline)
    : IStreamOperation<TRequest, TItem> {
    /// <inheritdoc />
    public ValueTask<Result<IAsyncEnumerable<TItem>>> HandleAsync(TRequest request, CancellationToken ct) {
        return pipeline.HandleAsync(request, ct);
    }
}
