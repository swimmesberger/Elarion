using Elarion.Abstractions;

namespace Elarion.Pipeline;

/// <summary>
/// The innermost handler of a pipeline whose handler declares its own errors (ADR-0170): runs the handler and converts
/// its <c>Result&lt;T, TError1, …&gt;</c> into the <see cref="Result{T}"/> every stage and transport works with. A declared
/// error becomes an <see cref="AppError"/> with the error's code and kind whose <see cref="AppError.Data"/> is the error.
/// The generator attaches it and supplies the conversion, written from the cases' <see cref="DeclaredErrorAttribute"/>.
/// </summary>
/// <typeparam name="TRequest">The request type.</typeparam>
/// <typeparam name="TResponse">The success type.</typeparam>
/// <typeparam name="TResult">The handler's result with declared errors.</typeparam>
public sealed class ErrorUnionHandler<TRequest, TResponse, TResult>(
    IHandler<TRequest, TResult> inner,
    Func<TResult, Result<TResponse>> toResult) : IHandler<TRequest, Result<TResponse>> {
    /// <inheritdoc />
    public async ValueTask<Result<TResponse>> HandleAsync(TRequest request, CancellationToken ct) {
        return toResult(await inner.HandleAsync(request, ct).ConfigureAwait(false));
    }
}

/// <summary>
/// The handler with declared errors as a caller in process resolves it (ADR-0170): runs the whole pipeline, which answers
/// with <see cref="Result{T}"/>, and converts the answer back into the handler's <c>Result&lt;T, TError1, …&gt;</c>. An
/// <see cref="AppError"/> that carries a declared error under its code becomes that case again; every other error,
/// from the pipeline or forwarded by the handler, stays the <see cref="AppError"/> case. The generator registers it and
/// supplies the conversion.
/// </summary>
/// <typeparam name="TRequest">The request type.</typeparam>
/// <typeparam name="TResponse">The success type.</typeparam>
/// <typeparam name="TResult">The handler's result with declared errors.</typeparam>
public sealed class ErrorUnionCaller<TRequest, TResponse, TResult>(
    IHandler<TRequest, Result<TResponse>> pipeline,
    Func<Result<TResponse>, TResult> fromResult) : IHandler<TRequest, TResult> {
    /// <inheritdoc />
    public async ValueTask<TResult> HandleAsync(TRequest request, CancellationToken ct) {
        return fromResult(await pipeline.HandleAsync(request, ct).ConfigureAwait(false));
    }
}
