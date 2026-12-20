using Elarion.Abstractions;
using Elarion.Abstractions.Pipeline;

namespace Elarion.Pipeline;

/// <summary>
/// Runs an operation that admits its caller without a check of its own (<c>[AllowAnonymous]</c>) as an
/// <see cref="ApplicationCall"/>, so the handlers it sends in process run on behalf of the application, exactly like the
/// handlers an operation that <see cref="AuthorizationDecorator{TRequest,TResponse}"/> admitted sends (ADR-0245,
/// FR-018). The generator attaches it in the authorization decorator's place.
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
