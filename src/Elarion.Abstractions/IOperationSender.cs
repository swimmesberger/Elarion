namespace Elarion.Abstractions;

/// <summary>
/// A typed send through the way in (ADR-0246): resolves <see cref="IOperation{TRequest, TResponse}"/> with a
/// <see cref="Result{T}"/> response from the scope it was resolved from and calls it, so the scope's user is checked as
/// the caller of the operation. It has the shape of <see cref="IHandlerSender"/>, which sends the handler as the
/// application and checks no caller.
/// </summary>
/// <remarks>
/// <para>
/// Take it in code that holds a request and a scope and serves a caller: a route or a middleware written by hand, the
/// delegate of a delegate route, a transport of its own. Code that runs for the application (a handler, a job, a hosted
/// service, a seed) takes <see cref="IHandlerSender"/>.
/// </para>
/// <para>
/// Only an operation has a way in: for a request whose handler carries no <c>[Operation]</c> the send throws an
/// <see cref="InvalidOperationException"/> that names the request, <c>[Operation]</c> and <see cref="IHandlerSender"/>.
/// </para>
/// </remarks>
/// <example>
/// <code>
/// app.MapPost("/orders/{id}/approve", async (Guid id, IOperationSender sender, CancellationToken ct) =&gt;
///     ElarionHttpResults.ToResult(await sender.SendAsync(new ApproveOrder.Command(id), ct)));
/// </code>
/// </example>
public interface IOperationSender {
    /// <summary>
    /// Resolves <see cref="IOperation{TRequest, TResponse}"/> (with a <c>Result&lt;TResponse&gt;</c> response) from the
    /// scope and calls it, returning its <see cref="Result{T}"/>.
    /// </summary>
    /// <exception cref="InvalidOperationException">The request's handler is no operation, so it has no way in.</exception>
    /// <typeparam name="TRequest">The request type.</typeparam>
    /// <typeparam name="TResponse">The success value type.</typeparam>
    ValueTask<Result<TResponse>> SendAsync<TRequest, TResponse>(TRequest request, CancellationToken ct = default)
        where TRequest : notnull;

    /// <summary>
    /// Fully inferred send for requests implementing the self-typed marker <see cref="IRequest{TSelf, TResponse}"/>:
    /// both generic arguments are inferred from <paramref name="request"/>. Sends through the same typed resolution as
    /// <see cref="SendAsync{TRequest, TResponse}(TRequest, CancellationToken)"/>.
    /// </summary>
    /// <typeparam name="TRequest">The request type (inferred).</typeparam>
    /// <typeparam name="TResponse">The success value type (inferred from the marker).</typeparam>
    ValueTask<Result<TResponse>> SendAsync<TRequest, TResponse>(
        IRequest<TRequest, TResponse> request, CancellationToken ct = default)
        where TRequest : notnull, IRequest<TRequest, TResponse> {
        return SendAsync<TRequest, TResponse>((TRequest)request, ct);
    }
}
