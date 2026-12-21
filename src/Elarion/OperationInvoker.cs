using System.Runtime.CompilerServices;
using Elarion.Abstractions;
using Elarion.Abstractions.Dispatch;
using Elarion.Pipeline;
using Microsoft.Extensions.DependencyInjection;

namespace Elarion;

/// <summary>
/// The typed-direct entry point for invoking an operation from a transport: it creates a seeded per-call DI scope,
/// resolves the operation's way in, <see cref="IOperation{TRequest,TResponse}"/> (ADR-0246), invokes it, and owns the
/// scope's disposal. This is the sibling of the JSON-RPC/MCP name-based dispatch path
/// (<c>JsonRpcDispatcher</c> / <c>RpcToolInvoker</c>) for transports that already know the static handler type
/// (e.g. gRPC mapping a proto to a request, or a console command).
/// </summary>
/// <remarks>
/// The operation runs through its full decorator pipeline (tracing, validation, authorization, resilience,
/// caching) because the way in is that chain, with the check of who may call in its authorization stage.
/// Pass a <see cref="DispatchScopeContext"/> carrying the caller's identity (and any other per-call state) so
/// the registered <see cref="IDispatchScopeInitializer"/> instances seed the scope before the handler runs —
/// e.g. <c>new DispatchScopeContext().Set&lt;ClaimsPrincipal&gt;(principal)</c> makes <c>ICurrentUser</c>
/// resolve inside the handler.
/// <para>
/// A call through it is a caller's call, wherever it is made: the way in checks who may call against the user of the
/// context. A handler without <c>[Operation]</c> has no way in, so it cannot be invoked here. Code of the application
/// that sends a handler in process uses <see cref="IHandlerSender"/>.
/// </para>
/// </remarks>
public static class OperationInvoker {
    /// <summary>
    /// Invokes the handler for <paramref name="request"/> in a fresh seeded scope created from
    /// <paramref name="rootProvider"/> and returns its <see cref="Result{T}"/>.
    /// </summary>
    /// <typeparam name="TRequest">The handler request type.</typeparam>
    /// <typeparam name="TResponse">The handler success value type.</typeparam>
    /// <param name="rootProvider">The provider to create the per-call scope from (the app root, or a request scope).</param>
    /// <param name="request">The request to handle.</param>
    /// <param name="context">The values captured at the call boundary (e.g. the authenticated principal), or <see langword="null"/>.</param>
    /// <param name="ct">A cancellation token flowed into the handler.</param>
    /// <returns>The handler's <see cref="Result{T}"/>.</returns>
    /// <remarks>Pooled state machine: this is a per-request framework path where suspension is the common
    /// case (any real handler awaits I/O), and the pooled builder keeps that suspension allocation-free —
    /// the same mechanism the TCP outbound writer uses (ADR-0066).</remarks>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    public static async ValueTask<Result<TResponse>> InvokeAsync<TRequest, TResponse>(
        IServiceProvider rootProvider,
        TRequest request,
        DispatchScopeContext? context = null,
        CancellationToken ct = default)
        where TRequest : notnull {
        ArgumentNullException.ThrowIfNull(rootProvider);

        // A transport is always a caller's entry (ADR-0245): it calls the way in, which checks who may call.
        await using var scope = rootProvider.CreateDispatchScope(context);
        var operation = scope.ServiceProvider.GetRequiredService<IOperation<TRequest, Result<TResponse>>>();
        return await operation.HandleAsync(request, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Fully inferred invoke for requests implementing the self-typed marker
    /// <see cref="IRequest{TSelf, TResponse}"/>: both generic arguments are inferred from
    /// <paramref name="request"/> — <c>await OperationInvoker.InvokeAsync(provider, new GetClient.Query(id), context, ct)</c>.
    /// Dispatches through the same typed resolution as
    /// <see cref="InvokeAsync{TRequest, TResponse}(IServiceProvider, TRequest, DispatchScopeContext?, CancellationToken)"/>.
    /// </summary>
    /// <typeparam name="TRequest">The handler request type (inferred).</typeparam>
    /// <typeparam name="TResponse">The handler success value type (inferred from the marker).</typeparam>
    /// <param name="rootProvider">The provider to create the per-call scope from (the app root, or a request scope).</param>
    /// <param name="request">The request to handle.</param>
    /// <param name="context">The values captured at the call boundary (e.g. the authenticated principal), or <see langword="null"/>.</param>
    /// <param name="ct">A cancellation token flowed into the handler.</param>
    /// <returns>The handler's <see cref="Result{T}"/>.</returns>
    public static ValueTask<Result<TResponse>> InvokeAsync<TRequest, TResponse>(
        IServiceProvider rootProvider,
        IRequest<TRequest, TResponse> request,
        DispatchScopeContext? context = null,
        CancellationToken ct = default)
        where TRequest : notnull, IRequest<TRequest, TResponse> {
        ArgumentNullException.ThrowIfNull(request);

        return InvokeAsync<TRequest, TResponse>(rootProvider, (TRequest)request, context, ct);
    }
}
