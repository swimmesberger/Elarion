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

    /// <summary>Sends <paramref name="request"/> to its handler in this scope, through the handler's decorators.</summary>
    /// <typeparam name="TRequest">The request type.</typeparam>
    /// <typeparam name="TResponse">The success value type.</typeparam>
    /// <param name="request">The request.</param>
    /// <param name="cancellationToken">Cancels the handler.</param>
    public ValueTask<Result<TResponse>> SendAsync<TRequest, TResponse>(TRequest request,
        CancellationToken cancellationToken = default)
        where TRequest : notnull {
        return GetRequiredService<IHandlerSender>().SendAsync<TRequest, TResponse>(request, cancellationToken);
    }

    /// <summary>Sends <paramref name="request"/> to its handler in this scope; both type arguments are inferred.</summary>
    /// <typeparam name="TRequest">The request type (inferred).</typeparam>
    /// <typeparam name="TResponse">The success value type (inferred from the marker).</typeparam>
    /// <param name="request">The request.</param>
    /// <param name="cancellationToken">Cancels the handler.</param>
    public ValueTask<Result<TResponse>> SendAsync<TRequest, TResponse>(IRequest<TRequest, TResponse> request,
        CancellationToken cancellationToken = default)
        where TRequest : notnull, IRequest<TRequest, TResponse> {
        return GetRequiredService<IHandlerSender>().SendAsync(request, cancellationToken);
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
