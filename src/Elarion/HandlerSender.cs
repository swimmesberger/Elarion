using Elarion.Abstractions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Elarion;

/// <summary>
/// The default <see cref="IHandlerSender"/>: resolves the decorated <see cref="IHandler{TRequest,TResponse}"/>
/// from the ambient scope and invokes it. Registered scoped, so the injected <see cref="IServiceProvider"/> is
/// the caller's scope — the send runs in the caller's transaction.
/// </summary>
internal sealed class HandlerSender(IServiceProvider serviceProvider) : IHandlerSender {
    public ValueTask<Result<TResponse>> SendAsync<TRequest, TResponse>(TRequest request, CancellationToken ct = default)
        where TRequest : notnull {
        ArgumentNullException.ThrowIfNull(request);
        var handler = serviceProvider.GetService<IHandler<TRequest, Result<TResponse>>>()
                      ?? throw NoHandler(typeof(TRequest), typeof(TResponse));
        return handler.HandleAsync(request, ct);
    }

    private static InvalidOperationException NoHandler(Type requestType, Type responseType) {
        return new InvalidOperationException(
            $"No handler of {requestType.FullName} that answers Result<{responseType.Name}> is registered."
            + PlainCommandHint.For(requestType, responseType));
    }
}
