using Elarion.Abstractions;
using Elarion.Abstractions.Dispatch;
using Elarion.Abstractions.Pipeline;
using Microsoft.Extensions.DependencyInjection;

namespace Elarion.Testing;

/// <summary>
/// The concurrent test call: sends a command, or runs any call, many times at once and returns every result, so a
/// test states what concurrent writers get in one assertion ("exactly one succeeds, the others get
/// <c>concurrency.conflict</c>"). A test that sends one request at a time passes whatever the handler does when two
/// run together; this is the call that makes them run together.
/// </summary>
/// <remarks>
/// <para>
/// Every copy runs on its own thread-pool task and, for the forms that take a provider, in its own DI scope, as two
/// requests would. The copies are released together: each first prepares (its scope, its handler) and then waits at a
/// barrier until every copy has prepared, so none has finished before the last one starts. That makes the overlap as
/// likely as a test can make it; it cannot force an interleaving, and a test asserts what holds for every one.
/// </para>
/// <para>
/// The results come back in the order of the copies' indexes. A copy that throws faults the returned task with its
/// exception, after every copy has ended.
/// </para>
/// <para>
/// <c>SendAsync</c> sends as callers do: each copy is a caller, whose identity the context seeds, and it calls the
/// operation through its way in (<see cref="IOperation{TRequest, TResponse}"/>), which checks who may call, as a transport
/// does. A request whose handler is no operation has no way in, and <c>SendAsync</c> refuses it. To race the
/// application's own sends, which nobody is asked about, use
/// <see cref="RunAsync{T}(IServiceProvider, int, Func{IServiceProvider, int, CancellationToken, Task{T}}, CancellationToken)"/>
/// and send through <see cref="IHandlerSender"/> in each copy.
/// </para>
/// <para>
/// Run it against a database. The in-memory unit of work has no transaction and serializes nothing, so it cannot prove
/// such a test: <see cref="SendAsync{TRequest, TResponse}(IServiceProvider, TRequest, int, DispatchScopeContext?, CancellationToken)"/>
/// refuses a host whose unit of work does not roll back (<see cref="IUnitOfWork.SupportsRollback"/>).
/// </para>
/// </remarks>
/// <example>
/// <code>
/// // Eight people save the same order from the same version: one wins, seven are told to reload.
/// var results = await ConcurrentCalls.SendAsync(host.Services, new RenameOrder.Command(id, "New", Version: 3), count: 8);
///
/// results.Should().ContainSingle(result => result.IsSuccess);
/// results.Where(result => !result.IsSuccess)
///     .Should().AllSatisfy(result => result.Error.Code.Should().Be(ErrorCodes.ConcurrencyConflict));
/// </code>
/// </example>
public static class ConcurrentCalls {
    /// <summary>
    /// Sends <paramref name="request"/> <paramref name="count"/> times at once, each in its own seeded dispatch scope
    /// through the operation's way in (who may call, then the handler's full pipeline, its transaction included), and
    /// returns every result.
    /// </summary>
    /// <typeparam name="TRequest">The request type.</typeparam>
    /// <typeparam name="TResponse">The handler's success value type.</typeparam>
    /// <param name="services">The host's root provider.</param>
    /// <param name="request">The request every copy sends.</param>
    /// <param name="count">How many copies run at once; at least one.</param>
    /// <param name="context">The values each scope is seeded with (the caller's identity), or <see langword="null"/>.</param>
    /// <param name="cancellationToken">Cancels every copy.</param>
    /// <returns>The result of each copy, in the order of the copies.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="count"/> is less than one.</exception>
    /// <exception cref="InvalidOperationException">
    /// The host's unit of work does not roll back (the in-memory one), or the request's handler is no operation.
    /// </exception>
    public static Task<IReadOnlyList<Result<TResponse>>> SendAsync<TRequest, TResponse>(
        IServiceProvider services, TRequest request, int count, DispatchScopeContext? context = null,
        CancellationToken cancellationToken = default)
        where TRequest : notnull {
        ArgumentNullException.ThrowIfNull(request);
        return SendAsync<TRequest, TResponse>(services, _ => request, count, context, cancellationToken);
    }

    /// <summary>
    /// The inferred form of <see cref="SendAsync{TRequest, TResponse}(IServiceProvider, TRequest, int, DispatchScopeContext?, CancellationToken)"/>
    /// for a request that implements <see cref="IRequest{TSelf, TResponse}"/>.
    /// </summary>
    /// <typeparam name="TRequest">The request type (inferred).</typeparam>
    /// <typeparam name="TResponse">The handler's success value type (inferred from the marker).</typeparam>
    /// <param name="services">The host's root provider.</param>
    /// <param name="request">The request every copy sends.</param>
    /// <param name="count">How many copies run at once; at least one.</param>
    /// <param name="context">The values each scope is seeded with, or <see langword="null"/>.</param>
    /// <param name="cancellationToken">Cancels every copy.</param>
    /// <returns>The result of each copy, in the order of the copies.</returns>
    public static Task<IReadOnlyList<Result<TResponse>>> SendAsync<TRequest, TResponse>(
        IServiceProvider services, IRequest<TRequest, TResponse> request, int count,
        DispatchScopeContext? context = null, CancellationToken cancellationToken = default)
        where TRequest : notnull, IRequest<TRequest, TResponse> {
        ArgumentNullException.ThrowIfNull(request);
        return SendAsync<TRequest, TResponse>(services, (TRequest)request, count, context, cancellationToken);
    }

    /// <summary>
    /// Sends the request <paramref name="request"/> makes for each copy's index, <paramref name="count"/> copies at
    /// once, each in its own seeded dispatch scope through the operation's way in, and returns every result: for copies
    /// that differ, such as eight people booking the last seat each for themselves.
    /// </summary>
    /// <typeparam name="TRequest">The request type.</typeparam>
    /// <typeparam name="TResponse">The handler's success value type.</typeparam>
    /// <param name="services">The host's root provider.</param>
    /// <param name="request">Makes the request of the copy with the given index (from zero).</param>
    /// <param name="count">How many copies run at once; at least one.</param>
    /// <param name="context">The values each scope is seeded with, or <see langword="null"/>.</param>
    /// <param name="cancellationToken">Cancels every copy.</param>
    /// <returns>The result of each copy, in the order of the copies.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="count"/> is less than one.</exception>
    /// <exception cref="InvalidOperationException">
    /// The host's unit of work does not roll back (the in-memory one), or the request's handler is no operation.
    /// </exception>
    public static async Task<IReadOnlyList<Result<TResponse>>> SendAsync<TRequest, TResponse>(
        IServiceProvider services, Func<int, TRequest> request, int count, DispatchScopeContext? context = null,
        CancellationToken cancellationToken = default)
        where TRequest : notnull {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(request);
        ArgumentOutOfRangeException.ThrowIfLessThan(count, 1);
        await using (var probe = services.CreateAsyncScope()) {
            if (probe.ServiceProvider.GetService<IUnitOfWork>() is { SupportsRollback: false })
                throw new InvalidOperationException(
                    "Concurrent calls need a database: the host's unit of work has no transaction that rolls back (the " +
                    "in-memory one), so it serializes nothing and cannot prove what concurrent writers get. Register the " +
                    "database the application runs on (AddElarionPostgreSql, AddElarionSqlite) in the test host.");
            if (!HasWayIn<TRequest, TResponse>(probe.ServiceProvider))
                throw new InvalidOperationException(
                    $"{typeof(TRequest).FullName} has no way in: its handler carries no [Operation], so no caller reaches " +
                    "it, and ConcurrentCalls.SendAsync sends as callers do. Add [Operation] to the handler to let callers " +
                    "reach it, or race the application's own sends with ConcurrentCalls.RunAsync, sending through " +
                    "IHandlerSender in each copy.");
        }

        return await RunCoreAsync(count, async (index, barrier, ct) => {
            var message = request(index);
            var scope = services.CreateDispatchScope(context);
            await using (scope.ConfigureAwait(false)) {
                var wayIn = scope.ServiceProvider.GetRequiredService<IOperation<TRequest, Result<TResponse>>>();
                await barrier().ConfigureAwait(false);
                return await wayIn.HandleAsync(message, ct).ConfigureAwait(false);
            }
        }, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Runs <paramref name="call"/> <paramref name="count"/> times at once, each with its own DI scope created from
    /// <paramref name="services"/>, and returns every result: for work that is not one handler, such as a store or a
    /// session used directly.
    /// </summary>
    /// <typeparam name="T">The result of one call.</typeparam>
    /// <param name="services">The provider each copy's scope is created from.</param>
    /// <param name="count">How many copies run at once; at least one.</param>
    /// <param name="call">One copy: its scope's provider, its index (from zero), and the cancellation token.</param>
    /// <param name="cancellationToken">Cancels every copy.</param>
    /// <returns>The result of each copy, in the order of the copies.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="count"/> is less than one.</exception>
    public static Task<IReadOnlyList<T>> RunAsync<T>(
        IServiceProvider services, int count, Func<IServiceProvider, int, CancellationToken, Task<T>> call,
        CancellationToken cancellationToken = default) {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(call);
        ArgumentOutOfRangeException.ThrowIfLessThan(count, 1);

        return RunCoreAsync(count, async (index, barrier, ct) => {
            var scope = services.CreateAsyncScope();
            await using (scope.ConfigureAwait(false)) {
                await barrier().ConfigureAwait(false);
                return await call(scope.ServiceProvider, index, ct).ConfigureAwait(false);
            }
        }, cancellationToken);
    }

    /// <summary>
    /// Runs <paramref name="call"/> <paramref name="count"/> times at once and returns every result: for any delegate,
    /// such as a session the test opens itself.
    /// </summary>
    /// <typeparam name="T">The result of one call.</typeparam>
    /// <param name="count">How many copies run at once; at least one.</param>
    /// <param name="call">One copy: its index (from zero) and the cancellation token.</param>
    /// <param name="cancellationToken">Cancels every copy.</param>
    /// <returns>The result of each copy, in the order of the copies.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="count"/> is less than one.</exception>
    public static Task<IReadOnlyList<T>> RunAsync<T>(
        int count, Func<int, CancellationToken, Task<T>> call, CancellationToken cancellationToken = default) {
        ArgumentNullException.ThrowIfNull(call);
        ArgumentOutOfRangeException.ThrowIfLessThan(count, 1);

        return RunCoreAsync(count, async (index, barrier, ct) => {
            await barrier().ConfigureAwait(false);
            return await call(index, ct).ConfigureAwait(false);
        }, cancellationToken);
    }

    private static bool HasWayIn<TRequest, TResponse>(IServiceProvider provider) {
        return provider.GetService<IServiceProviderIsService>() is { } probe
            ? probe.IsService(typeof(IOperation<TRequest, Result<TResponse>>))
            : provider.GetService<IOperation<TRequest, Result<TResponse>>>() is not null;
    }

    // Each copy prepares, then calls its barrier, which returns once every copy has called it (or ended without).
    private static async Task<IReadOnlyList<T>> RunCoreAsync<T>(
        int count, Func<int, Func<Task>, CancellationToken, Task<T>> copy, CancellationToken cancellationToken) {
        var barrier = new StartLine(count);
        var copies = new Task<T>[count];
        for (var i = 0; i < count; i++) {
            var index = i;
            copies[i] = Task.Run(async () => {
                var arrival = barrier.Arrival(cancellationToken);
                try {
                    return await copy(index, arrival.PassAsync, cancellationToken).ConfigureAwait(false);
                }
                finally {
                    // A copy that failed before the barrier still counts, so the others are not kept waiting.
                    arrival.Arrive();
                }
            }, CancellationToken.None);
        }

        // WhenAll waits for every copy before it rethrows, so no copy outlives the call.
        return await Task.WhenAll(copies).ConfigureAwait(false);
    }

    private sealed class StartLine(int count) {
        private readonly TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _arrived;

        public Arrival Arrival(CancellationToken cancellationToken) {
            return new Arrival(this, cancellationToken);
        }

        public void Arrive() {
            if (Interlocked.Increment(ref _arrived) == count) _released.TrySetResult();
        }

        public Task WaitAsync(CancellationToken cancellationToken) {
            return _released.Task.WaitAsync(cancellationToken);
        }
    }

    private sealed class Arrival(StartLine barrier, CancellationToken cancellationToken) {
        private int _arrived;

        public Task PassAsync() {
            Arrive();
            return barrier.WaitAsync(cancellationToken);
        }

        public void Arrive() {
            if (Interlocked.Exchange(ref _arrived, 1) == 0) barrier.Arrive();
        }
    }
}
