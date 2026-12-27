using Elarion.Abstractions;

namespace Elarion.Pipeline;

/// <summary>
/// The first stage of the way in of an operation with a <see cref="RateLimitAttribute"/> (ADR-0286): it counts the call
/// when the transport did not ask before it read the arguments, and lets it pass when it did. The handler's own pipeline,
/// which the application resolves, does not have it.
/// </summary>
/// <remarks>Outside the audit stages, so a refused call leaves no record; attached by the generator.</remarks>
/// <param name="inner">The rest of the way in.</param>
/// <param name="admission">The admission of the scope.</param>
/// <param name="policy">The policy the operation names.</param>
/// <param name="operation">The operation's name.</param>
public sealed class RateLimitDecorator<TRequest, TResponse>(
    IHandler<TRequest, TResponse> inner, OperationAdmission admission, string policy, string operation
) : IHandler<TRequest, TResponse>
    where TResponse : IResultFailureFactory<TResponse> {
    /// <inheritdoc />
    public async ValueTask<TResponse> HandleAsync(TRequest request, CancellationToken ct) {
        if (await admission.EnterAsync(typeof(TRequest), policy, operation, ct).ConfigureAwait(false) is { } refusal)
            return TResponse.Failure(refusal);

        return await inner.HandleAsync(request, ct).ConfigureAwait(false);
    }
}

/// <summary>
/// The first stage of the way in of a stream operation with a <see cref="RateLimitAttribute"/>, as
/// <see cref="RateLimitDecorator{TRequest, TResponse}"/> is of an operation: starting the stream is the call that counts.
/// </summary>
/// <param name="inner">The rest of the way in.</param>
/// <param name="admission">The admission of the scope.</param>
/// <param name="policy">The policy the operation names.</param>
/// <param name="operation">The operation's name.</param>
public sealed class StreamRateLimitDecorator<TRequest, TItem>(
    IStreamHandler<TRequest, TItem> inner, OperationAdmission admission, string policy, string operation
) : IStreamHandler<TRequest, TItem> {
    /// <inheritdoc />
    public async ValueTask<Result<IAsyncEnumerable<TItem>>> HandleAsync(TRequest request, CancellationToken ct) {
        if (await admission.EnterAsync(typeof(TRequest), policy, operation, ct).ConfigureAwait(false) is { } refusal)
            return refusal;

        return await inner.HandleAsync(request, ct).ConfigureAwait(false);
    }
}
