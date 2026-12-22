namespace Elarion.Abstractions;

/// <summary>
/// The way in to a stream operation (ADR-0246): the stream handler's pipeline as a caller reaches it, the same stages
/// in the same order as <see cref="IStreamHandler{TRequest, TItem}"/>, with the check of who may call in the place of
/// authorization. A transport resolves it; the application's own code resolves the stream handler.
/// </summary>
/// <remarks>
/// The generated registration of a stream handler that carries <c>[Operation]</c> registers both. A stream handler
/// without <c>[Operation]</c>, and one registered by hand, has no way in. As with
/// <see cref="IStreamHandler{TRequest, TItem}"/>, a failed start rejects the caller before any item is produced.
/// </remarks>
/// <typeparam name="TRequest">The request type.</typeparam>
/// <typeparam name="TItem">The item type yielded after the start succeeded.</typeparam>
public interface IStreamOperation<in TRequest, TItem> {
    /// <summary>Checks who may call, then accepts or rejects the request and returns its lazy sequence.</summary>
    ValueTask<Result<IAsyncEnumerable<TItem>>> HandleAsync(TRequest request, CancellationToken ct);
}
