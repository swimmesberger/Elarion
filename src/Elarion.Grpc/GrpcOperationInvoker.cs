using System.Security.Claims;
using Elarion.Abstractions;
using Elarion.Abstractions.Dispatch;
using Grpc.Core;

namespace Elarion.Grpc;

/// <summary>
/// Invokes an Elarion handler from a unary gRPC service override while keeping protobuf mapping and
/// authentication application-owned.
/// </summary>
/// <remarks>
/// The hosting application configures an <see cref="IGrpcPrincipalFactory"/> once. A service method can pass its
/// already-mapped application request and exact <see cref="ServerCallContext"/>, or use the convenience overload
/// with explicit wire/application mappings. This adapter creates the per-call dispatch context, flows cancellation,
/// then uses <see cref="OperationInvoker"/> so the decorated handler chain remains the only path to application code.
/// It does not host gRPC or infer protobuf mappings. Request-driven server streams use
/// <see cref="GrpcStreamOperationInvoker"/>.
/// </remarks>
public sealed class GrpcOperationInvoker(
    IServiceProvider services,
    IGrpcPrincipalFactory principalFactory,
    IAppErrorTranslator<RpcException> errorTranslator) {
    /// <summary>
    /// Invokes an application request directly, returning its successful application response or throwing the
    /// translated <see cref="RpcException"/> for a failed <see cref="Result{T}"/>.
    /// </summary>
    /// <typeparam name="TRequest">The application handler request type.</typeparam>
    /// <typeparam name="TResponse">The application handler success type.</typeparam>
    /// <param name="request">The application request to dispatch.</param>
    /// <param name="callContext">The exact gRPC context for this call.</param>
    /// <returns>The successful application response.</returns>
    /// <exception cref="RpcException">The registered gRPC translator's representation of a failed result.</exception>
    public async Task<TResponse> InvokeUnaryAsync<TRequest, TResponse>(
        TRequest request,
        ServerCallContext callContext)
        where TRequest : notnull {
        ArgumentNullException.ThrowIfNull(callContext);

        var principal = principalFactory.CreatePrincipal(callContext);
        ArgumentNullException.ThrowIfNull(principal);

        var context = new DispatchScopeContext();
        context.Set(principal);
        context.Set(callContext);
        context.Set(GrpcPeer.AddressOf(callContext));

        var result = await OperationInvoker.InvokeAsync<TRequest, TResponse>(
            services,
            request,
            context,
            callContext.CancellationToken).ConfigureAwait(false);

        if (result.IsSuccess) return result.Value;

        throw errorTranslator.Translate(result.Error);
    }

    /// <summary>
    /// Fully inferred unary invoke for requests implementing the self-typed marker
    /// <see cref="IRequest{TSelf, TResponse}"/>: both generic arguments are inferred from
    /// <paramref name="request"/> — <c>await invoker.InvokeUnaryAsync(new GetClient.Query(id), context)</c>.
    /// </summary>
    /// <typeparam name="TRequest">The application handler request type (inferred).</typeparam>
    /// <typeparam name="TResponse">The application handler success type (inferred from the marker).</typeparam>
    /// <param name="request">The application request to dispatch.</param>
    /// <param name="callContext">The exact gRPC context for this call.</param>
    /// <returns>The successful application response.</returns>
    /// <exception cref="RpcException">The registered gRPC translator's representation of a failed result.</exception>
    public Task<TResponse> InvokeUnaryAsync<TRequest, TResponse>(
        IRequest<TRequest, TResponse> request,
        ServerCallContext callContext)
        where TRequest : notnull, IRequest<TRequest, TResponse> {
        ArgumentNullException.ThrowIfNull(request);

        return InvokeUnaryAsync<TRequest, TResponse>((TRequest)request, callContext);
    }

    /// <summary>
    /// Maps and invokes a unary gRPC request, returning its mapped success response or throwing the translated
    /// <see cref="RpcException"/> for a failed <see cref="Result{T}"/>.
    /// </summary>
    /// <typeparam name="TWireRequest">The generated protobuf request type.</typeparam>
    /// <typeparam name="TWireResponse">The generated protobuf response type.</typeparam>
    /// <typeparam name="TRequest">The application handler request type.</typeparam>
    /// <typeparam name="TResponse">The application handler success type.</typeparam>
    /// <param name="wireRequest">The request received from gRPC.</param>
    /// <param name="callContext">The exact gRPC context for this call.</param>
    /// <param name="mapRequest">Maps the protobuf request into the application request.</param>
    /// <param name="mapResponse">Maps the successful application response into the protobuf response.</param>
    /// <returns>The mapped gRPC response.</returns>
    /// <exception cref="RpcException">The registered gRPC translator's representation of a failed result.</exception>
    public async Task<TWireResponse> InvokeUnaryAsync<TWireRequest, TWireResponse, TRequest, TResponse>(
        TWireRequest wireRequest,
        ServerCallContext callContext,
        Func<TWireRequest, TRequest> mapRequest,
        Func<TResponse, TWireResponse> mapResponse)
        where TRequest : notnull {
        ArgumentNullException.ThrowIfNull(callContext);
        ArgumentNullException.ThrowIfNull(mapRequest);
        ArgumentNullException.ThrowIfNull(mapResponse);

        var response = await InvokeUnaryAsync<TRequest, TResponse>(
            mapRequest(wireRequest),
            callContext).ConfigureAwait(false);
        return mapResponse(response);
    }
}
