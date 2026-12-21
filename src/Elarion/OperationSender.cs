using Elarion.Abstractions;
using Microsoft.Extensions.DependencyInjection;

namespace Elarion;

/// <summary>
/// The default <see cref="IOperationSender"/>: resolves the way in, <see cref="IOperation{TRequest,TResponse}"/>, from
/// the scope it was resolved from and calls it, so the scope's user is checked as the operation's caller. Registered
/// scoped, as <see cref="HandlerSender"/> is.
/// </summary>
internal sealed class OperationSender(IServiceProvider serviceProvider) : IOperationSender {
    public ValueTask<Result<TResponse>> SendAsync<TRequest, TResponse>(TRequest request, CancellationToken ct = default)
        where TRequest : notnull {
        ArgumentNullException.ThrowIfNull(request);
        return serviceProvider.GetRequiredService<IOperation<TRequest, Result<TResponse>>>().HandleAsync(request, ct);
    }
}
