using System.Runtime.CompilerServices;
using Elarion.Abstractions;
using Elarion.Abstractions.Pipeline;
using Elarion.Abstractions.Results;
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
/// from another scope each open a connection of their own and do not see these writes, and a job the
/// handlers enqueued, the delivery of an event they published included, never runs; a test of such code commits and empties the tables instead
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

    /// <summary>
    /// The messages of queues the scope's session sees: those its transaction sent, which roll back with it, and those that
    /// committed (spec 0126, FR-029). Running them is <see cref="ElarionTestFixture.Queues"/>'s, after the test committed.
    /// </summary>
    public ElarionTestScopeQueues Queues => new(Services);

    /// <summary>
    /// The mails that wait and ended, as this scope's session sees them: also those the test enqueued and has not committed
    /// (spec 0158, FR-044). Sending them is <see cref="ElarionTestQueues.RunDueAsync"/>'s, after the test committed.
    /// </summary>
    public ElarionTestScopeMail Mail => new(Services);

    /// <summary>
    /// The published webhook events, as this scope's session sees them: also those the test published and has not committed (spec 0159).
    /// </summary>
    public ElarionTestScopeWebhooks Webhooks => new(Services);

    /// <summary>
    /// The entries of journals the scope's session sees: those its transaction appended, which roll back with it, and those
    /// that committed (spec 0113, FR-030). Running their consumers is <see cref="ElarionTestFixture.Journals"/>'s, after the
    /// test committed.
    /// </summary>
    public ElarionTestScopeJournals Journals => new(Services);

    /// <summary>
    /// The integration events the scope's session sees: those its transaction published, which roll back with it, and those
    /// that committed (spec 0127, FR-012). Delivering them is <see cref="ElarionTestFixture.Events"/>'s, after the test committed.
    /// </summary>
    public ElarionTestScopeEvents Events => new(Services);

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
                            + "reaches it. Send it with SendAsApplicationAsync, as the application does."
                            + PlainCommandHint.For(typeof(TRequest), typeof(TResponse)));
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
    /// Sends a plain <see cref="ICommand"/>, a command that answers nothing, to its operation in this scope as a caller;
    /// the type argument is inferred. See <see cref="SendAsync{TRequest,TResponse}(TRequest,CancellationToken)"/>.
    /// A command whose handler answers a value declares it (<c>ICommand&lt;TSelf, TResponse&gt;</c>), or is sent with both
    /// type arguments.
    /// </summary>
    /// <typeparam name="TCommand">The command type (inferred).</typeparam>
    /// <param name="command">The command.</param>
    /// <param name="cancellationToken">Cancels the handler.</param>
    [OverloadResolutionPriority(-1)]
    public async ValueTask<Result> SendAsync<TCommand>(TCommand command, CancellationToken cancellationToken = default)
        where TCommand : notnull, ICommand {
        var result = await SendAsync<TCommand, Unit>(command, cancellationToken).ConfigureAwait(false);
        return result.IsSuccess ? Result.Success() : Result.Failure(result.Error);
    }

    /// <summary>
    /// Sends <paramref name="request"/> to its handler in this scope as the application does, through
    /// <see cref="IHandlerSender"/>: the way to test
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
    public ValueTask<Result<TResponse>> SendAsApplicationAsync<TRequest, TResponse>(TRequest request,
        CancellationToken cancellationToken = default)
        where TRequest : notnull {
        return GetRequiredService<IHandlerSender>().SendAsync<TRequest, TResponse>(request, cancellationToken);
    }

    /// <summary>
    /// Sends <paramref name="request"/> to its handler in this scope as the application does; both type arguments are
    /// inferred. See <see cref="SendAsApplicationAsync{TRequest,TResponse}(TRequest,CancellationToken)"/>.
    /// </summary>
    /// <typeparam name="TRequest">The request type (inferred).</typeparam>
    /// <typeparam name="TResponse">The success value type (inferred from the marker).</typeparam>
    /// <param name="request">The request.</param>
    /// <param name="cancellationToken">Cancels the handler.</param>
    public ValueTask<Result<TResponse>> SendAsApplicationAsync<TRequest, TResponse>(
        IRequest<TRequest, TResponse> request, CancellationToken cancellationToken = default)
        where TRequest : notnull, IRequest<TRequest, TResponse> {
        return GetRequiredService<IHandlerSender>().SendAsync(request, cancellationToken);
    }

    /// <summary>
    /// Sends a plain <see cref="ICommand"/>, a command that answers nothing, to its handler in this scope as the application does;
    /// the type argument is inferred. See <see cref="SendAsApplicationAsync{TRequest,TResponse}(TRequest,CancellationToken)"/>.
    /// A command whose handler answers a value declares it (<c>ICommand&lt;TSelf, TResponse&gt;</c>), or is sent with both
    /// type arguments.
    /// </summary>
    /// <typeparam name="TCommand">The command type (inferred).</typeparam>
    /// <param name="command">The command.</param>
    /// <param name="cancellationToken">Cancels the handler.</param>
    [OverloadResolutionPriority(-1)]
    public ValueTask<Result> SendAsApplicationAsync<TCommand>(TCommand command, CancellationToken cancellationToken = default)
        where TCommand : notnull, ICommand {
        return GetRequiredService<IHandlerSender>().SendAsync(command, cancellationToken);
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
