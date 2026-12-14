using Elarion.Abstractions;

namespace Elarion.Pipeline;

/// <summary>
/// A handler that declares its own errors, as a transport resolves it (ADR-0210): runs the handler's pipeline, which
/// carries the handler's own <c>Result&lt;T, TError1, …&gt;</c>, and answers with the <see cref="Result{T}"/> every
/// transport reads. A declared error becomes an <see cref="AppError"/> with the error's code, kind and message whose
/// <see cref="AppError.Data"/> is the error; the result describes itself, so nothing is generated per handler.
/// </summary>
/// <remarks>
/// It stands outside every stage: the generator registers it as <c>IHandler&lt;TRequest, Result&lt;T&gt;&gt;</c> around
/// the pipeline, which is registered under the handler's own result. A caller in process resolves that registration
/// and gets the handler's result as it was returned, with no conversion.
/// </remarks>
/// <typeparam name="TRequest">The request type.</typeparam>
/// <typeparam name="TResponse">The success type.</typeparam>
/// <typeparam name="TResult">The handler's result with declared errors.</typeparam>
public sealed class ErrorUnionHandler<TRequest, TResponse, TResult>(IHandler<TRequest, TResult> inner)
    : IHandler<TRequest, Result<TResponse>>
    where TResult : IValueResult<TResult, TResponse> {
    /// <inheritdoc />
    public async ValueTask<Result<TResponse>> HandleAsync(TRequest request, CancellationToken ct) {
        var result = await inner.HandleAsync(request, ct).ConfigureAwait(false);
        return result.IsSuccess
            ? Result<TResponse>.Success(result.Value)
            : Result<TResponse>.Failure(result.Error);
    }
}
