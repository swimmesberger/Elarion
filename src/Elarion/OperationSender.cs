using Elarion.Abstractions;
using Microsoft.Extensions.DependencyInjection;

namespace Elarion;

/// <summary>
/// The default <see cref="IOperationSender"/>: resolves the way in, <see cref="IOperation{TRequest,TResponse}"/>, from
/// the scope it was resolved from and calls it, so the scope's user is checked as the operation's caller. A request
/// whose handler is no operation has no way in, and the send throws. Registered scoped, as <see cref="HandlerSender"/>
/// is.
/// </summary>
internal sealed class OperationSender(IServiceProvider serviceProvider) : IOperationSender {
    public ValueTask<Result<TResponse>> SendAsync<TRequest, TResponse>(TRequest request, CancellationToken ct = default)
        where TRequest : notnull {
        ArgumentNullException.ThrowIfNull(request);
        var operation = serviceProvider.GetService<IOperation<TRequest, Result<TResponse>>>()
                        ?? throw NoWayIn(typeof(TRequest), typeof(TResponse));
        return operation.HandleAsync(request, ct);
    }

    // A send to a handler that is no operation is a programming error, not an answer a caller should see (spec 0088,
    // FR-012): the request names both ways out.
    private static InvalidOperationException NoWayIn(Type requestType, Type responseType) {
        return new InvalidOperationException(
            $"{requestType.FullName} has no way in: its handler carries no [Operation], so no caller reaches it. Add "
            + "[Operation] to the handler to let callers reach it (with Transports = OperationTransports.None to keep it "
            + "off the transports that route by name), or send the request with IHandlerSender, as the application, "
            + "where who may call is not asked." + PlainCommandHint.For(requestType, responseType));
    }
}
