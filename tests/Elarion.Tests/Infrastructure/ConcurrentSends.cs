using Elarion.Abstractions;
using Elarion.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace Elarion.Tests.Infrastructure;

/// <summary>
/// The application's own sends of one handler, raced from scopes of their own. <c>ConcurrentCalls.SendAsync</c> calls
/// the way in, as a caller does (spec 0088, FR-016), and a handler a test registers by hand has none, so a test of what
/// concurrent sends of such a handler do runs them through <see cref="ConcurrentCalls"/>'s <c>RunAsync</c>, each copy
/// resolving the handler from its own scope, as the application's code does.
/// </summary>
internal static class ConcurrentSends {
    /// <summary>Sends <paramref name="request"/> <paramref name="count"/> times at once, each in its own scope.</summary>
    public static Task<IReadOnlyList<Result<TResponse>>> OfTheApplicationAsync<TRequest, TResponse>(
        IServiceProvider services, TRequest request, int count, CancellationToken ct) {
        return OfTheApplicationAsync<TRequest, TResponse>(services, _ => request, count, ct);
    }

    /// <summary>Sends the request each copy builds from its index, <paramref name="count"/> copies at once.</summary>
    public static Task<IReadOnlyList<Result<TResponse>>> OfTheApplicationAsync<TRequest, TResponse>(
        IServiceProvider services, Func<int, TRequest> request, int count, CancellationToken ct) {
        return ConcurrentCalls.RunAsync(services, count, async (scope, index, token) =>
            await scope.GetRequiredService<IHandler<TRequest, Result<TResponse>>>().HandleAsync(request(index), token),
            ct);
    }
}
