namespace Elarion.Abstractions;

/// <summary>
/// A result that holds a success value of <typeparamref name="TValue"/> or a failure: <see cref="Result{T}"/> and the
/// results with declared errors (<see cref="Result{T, TError1}"/> and its wider forms). A pipeline stage that rebuilds
/// a response (one that hides members of the value, stamps it, or reads it back from a store) is written against this
/// contract, so it carries whichever result the handler returns.
/// </summary>
/// <typeparam name="TSelf">The concrete result type.</typeparam>
/// <typeparam name="TValue">The success value.</typeparam>
/// <example>
/// <code>
/// public sealed class Stamp&lt;TRequest, TResponse, TValue&gt;(IHandler&lt;TRequest, TResponse&gt; inner)
///     : IHandler&lt;TRequest, TResponse&gt; where TResponse : IValueResult&lt;TResponse, TValue&gt; {
///     public async ValueTask&lt;TResponse&gt; HandleAsync(TRequest request, CancellationToken ct) {
///         var response = await inner.HandleAsync(request, ct);
///         return response.IsSuccess ? TResponse.Success(Stamped(response.Value)) : response;
///     }
/// }
/// </code>
/// </example>
public interface IValueResult<TSelf, TValue> : IResultError, IResultFailureFactory<TSelf>
    where TSelf : IValueResult<TSelf, TValue> {
    /// <summary>The success value. Only valid when <see cref="IResultLike.IsSuccess"/> is <see langword="true"/>.</summary>
    TValue Value { get; }

    /// <summary>Creates a successful result wrapping <paramref name="value"/>.</summary>
    static abstract TSelf Success(TValue value);
}
