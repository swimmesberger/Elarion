using Elarion.Abstractions;
using Elarion.Abstractions.Pipeline;
using Microsoft.Extensions.DependencyInjection;

namespace Elarion.Testing.Sql;

/// <summary>
/// A scope of the host under test inside a transaction that is rolled back when the scope is disposed (ADR-0154): the
/// default of Rails, Laravel, Django and Ecto, and the fastest clean state there is. The scope's SQL session began
/// the transaction, so every handler sent through <see cref="SendAsync{TRequest,TResponse}(TRequest,CancellationToken)"/>
/// joins it with a savepoint, an EF Core context enlisted in the session joins it too, and the test reads what the
/// handlers wrote before anything is committed.
/// </summary>
/// <remarks>
/// Only what runs in this scope is inside the transaction. An HTTP request, a background service and a handler sent
/// from another scope each open a connection of their own and do not see these writes, and an outbox message the
/// handlers wrote is never delivered; a test of such code commits and empties the tables instead
/// (<see cref="ElarionTestFixture.ResetAsync"/>). A handler that declares an isolation level other than the provider's
/// default cannot join the transaction and is refused.
/// </remarks>
public sealed class ElarionTestScope : IAsyncDisposable {
    private readonly AsyncServiceScope _scope;
    private readonly IUnitOfWorkScope _transaction;
    private int _disposed;

    internal ElarionTestScope(AsyncServiceScope scope, IUnitOfWorkScope transaction) {
        _scope = scope;
        _transaction = transaction;
    }

    /// <summary>The scope's services: the SQL session in the transaction, the handlers, the current user.</summary>
    public IServiceProvider Services => _scope.ServiceProvider;

    /// <summary>
    /// The jobs the scope's session sees: those its transaction enqueued, which roll back with it, and those that
    /// committed (spec 0068, FR-049). Only listed: a worker would not see the scope's uncommitted rows, so running them is
    /// <see cref="ElarionTestFixture.Jobs"/>'s, after the test committed.
    /// </summary>
    public ElarionTestScopeJobs Jobs => new(Services);

    /// <summary>Resolves a required service from <see cref="Services"/>.</summary>
    /// <typeparam name="T">The service type.</typeparam>
    public T GetRequiredService<T>() where T : notnull {
        return Services.GetRequiredService<T>();
    }

    /// <summary>
    /// Sends <paramref name="request"/> to its operation in this scope through the operation's way in,
    /// <see cref="IOperation{TRequest,TResponse}"/> (ADR-0246), as a caller with the scope's user: the operation checks
    /// who may call, as for a request that arrived on a transport. A handler that is no operation has no way in, so it
    /// cannot be sent here; send it with
    /// <see cref="SendAsApplicationAsync{TRequest,TResponse}(TRequest,CancellationToken)"/>.
    /// </summary>
    /// <typeparam name="TRequest">The request type.</typeparam>
    /// <typeparam name="TResponse">The success value type.</typeparam>
    /// <param name="request">The request.</param>
    /// <param name="cancellationToken">Cancels the handler.</param>
    /// <exception cref="InvalidOperationException">The handler of <typeparamref name="TRequest"/> is no operation.</exception>
    public ValueTask<Result<TResponse>> SendAsync<TRequest, TResponse>(TRequest request,
        CancellationToken cancellationToken = default)
        where TRequest : notnull {
        ArgumentNullException.ThrowIfNull(request);
        var operation = Services.GetService<IOperation<TRequest, Result<TResponse>>>()
                        ?? throw new InvalidOperationException(
                            $"{typeof(TRequest).Name} has no way in: its handler carries no [Operation], so no caller "
                            + "reaches it. Send it with SendAsApplicationAsync, as the application does.");
        return operation.HandleAsync(request, cancellationToken);
    }

    /// <summary>Sends <paramref name="request"/> to its handler in this scope; both type arguments are inferred.</summary>
    /// <typeparam name="TRequest">The request type (inferred).</typeparam>
    /// <typeparam name="TResponse">The success value type (inferred from the marker).</typeparam>
    /// <param name="request">The request.</param>
    /// <param name="cancellationToken">Cancels the handler.</param>
    public ValueTask<Result<TResponse>> SendAsync<TRequest, TResponse>(IRequest<TRequest, TResponse> request,
        CancellationToken cancellationToken = default)
        where TRequest : notnull, IRequest<TRequest, TResponse> {
        ArgumentNullException.ThrowIfNull(request);
        return SendAsync<TRequest, TResponse>((TRequest)request, cancellationToken);
    }

    /// <summary>
    /// Sends <paramref name="request"/> to its handler in this scope as the application does, through
    /// <see cref="IHandlerSender"/> inside an <see cref="Elarion.Abstractions.Pipeline.ApplicationCall"/>: the way to test
    /// a handler that is no operation (a step a job sends, a job's handler, an event consumer), which has no way in for
    /// <see cref="SendAsync{TRequest,TResponse}(TRequest,CancellationToken)"/> (ADR-0246). A handler sent this way is not
    /// asked who may call it,
    /// as when another handler sends it in process: no operation permission, no declared caller requirement, no global
    /// rule and no permission ceiling. Its <c>[RequireResource]</c> is checked against the scope's user.
    /// </summary>
    /// <typeparam name="TRequest">The request type.</typeparam>
    /// <typeparam name="TResponse">The success value type.</typeparam>
    /// <param name="request">The request.</param>
    /// <param name="cancellationToken">Cancels the handler.</param>
    public async ValueTask<Result<TResponse>> SendAsApplicationAsync<TRequest, TResponse>(TRequest request,
        CancellationToken cancellationToken = default)
        where TRequest : notnull {
        using var call = Elarion.Abstractions.Pipeline.ApplicationCall.Begin();
        return await GetRequiredService<IHandlerSender>().SendAsync<TRequest, TResponse>(request, cancellationToken);
    }

    /// <summary>
    /// Sends <paramref name="request"/> to its handler in this scope as the application does; both type arguments are
    /// inferred. See <see cref="SendAsApplicationAsync{TRequest,TResponse}(TRequest,CancellationToken)"/>.
    /// </summary>
    /// <typeparam name="TRequest">The request type (inferred).</typeparam>
    /// <typeparam name="TResponse">The success value type (inferred from the marker).</typeparam>
    /// <param name="request">The request.</param>
    /// <param name="cancellationToken">Cancels the handler.</param>
    public async ValueTask<Result<TResponse>> SendAsApplicationAsync<TRequest, TResponse>(
        IRequest<TRequest, TResponse> request, CancellationToken cancellationToken = default)
        where TRequest : notnull, IRequest<TRequest, TResponse> {
        using var call = Elarion.Abstractions.Pipeline.ApplicationCall.Begin();
        return await GetRequiredService<IHandlerSender>().SendAsync(request, cancellationToken);
    }

    /// <summary>Rolls the transaction back, with everything the scope wrote, and disposes the scope.</summary>
    public async ValueTask DisposeAsync() {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;

        try {
            await _transaction.DisposeAsync();
        }
        finally {
            await _scope.DisposeAsync();
        }
    }
}
