using Elarion.Abstractions;

namespace Elarion.Pipeline;

/// <summary>
/// Runs a handler that has no authorization decorator — an event consumer or an <c>[AllowAnonymous]</c> handler — as an
/// <see cref="ApplicationCall"/>, so the handlers it calls in process run on behalf of the application, exactly like the
/// handlers an admitted call calls (ADR-0141). The generator attaches it in the authorization decorator's place.
/// </summary>
/// <typeparam name="TRequest">The request type.</typeparam>
/// <typeparam name="TResponse">The response type.</typeparam>
public sealed class ApplicationCallDecorator<TRequest, TResponse>(IHandler<TRequest, TResponse> inner)
    : IHandler<TRequest, TResponse> {
    /// <inheritdoc />
    public async ValueTask<TResponse> HandleAsync(TRequest request, CancellationToken ct) {
        using var call = ApplicationCall.Begin();
        return await inner.HandleAsync(request, ct).ConfigureAwait(false);
    }
}
