using System.Diagnostics;
using System.Text.Json;
using Elarion.Abstractions;
using Elarion.Abstractions.Dispatch;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Elarion.JsonRpc.Mcp;

/// <summary>
/// The transport-neutral outcome of invoking a handler operation as a tool. Adapters (e.g. the MCP
/// <c>CallToolResult</c> mapper) project this onto their protocol's result type.
/// </summary>
public readonly record struct RpcToolResult {
    /// <summary>Whether the invocation failed.</summary>
    public required bool IsError { get; init; }

    /// <summary>On success, the JSON-serialized handler result; on error, the error message.</summary>
    public required string Text { get; init; }

    /// <summary>The JSON-RPC error code, when <see cref="IsError"/> is <see langword="true"/>.</summary>
    public int? ErrorCode { get; init; }

    /// <summary>
    /// The stable error code and the optional typed payload, when <see cref="IsError"/> is <see langword="true"/>
    /// and the failure came from a handler. Adapters serialize it with the dispatcher's options.
    /// </summary>
    public RpcErrorData? ErrorData { get; init; }

    /// <summary>
    /// What kind of failure it was, when a handler or what runs before it answered an error; <see langword="null"/> for an
    /// exception and for a method that does not exist. Codes are the application's own words, and a kind is not.
    /// </summary>
    public ErrorKind? ErrorKind { get; init; }
}

/// <summary>
/// What one tool call carries besides its arguments (ADR-0207): the values captured at the call boundary, an explicit
/// idempotency key, and the name the call is recorded under in telemetry.
/// </summary>
public sealed record RpcToolCallOptions {
    /// <summary>The values captured at the call boundary (e.g. the authenticated principal), or <see langword="null"/>.</summary>
    public DispatchScopeContext? Context { get; init; }

    /// <summary>
    /// The idempotency key of the call, for example the tool-call id an agent runtime assigns. It seeds an
    /// <c>[Idempotent]</c> operation and wins over a key in the arguments' <c>_meta</c>; <see langword="null"/> reads
    /// <c>_meta</c> as before.
    /// </summary>
    public string? IdempotencyKey { get; init; }

    /// <summary>
    /// The RPC system the call is recorded under (<c>rpc.system.name</c>, the span name's prefix and the metric's
    /// transport): <c>mcp</c> by default, <c>agent</c> for an agent's tool call.
    /// </summary>
    public string TelemetrySystem { get; init; } = "mcp";
}

/// <summary>
/// Invokes a registered operation through the shared <see cref="OperationDispatcher"/> as a tool call, owning the
/// per-invocation service scope. Centralizing the scope here keeps the invariant out of protocol adapters.
/// </summary>
public static class RpcToolInvoker {
    /// <summary>
    /// Dispatches <paramref name="methodName"/> (restricted to <paramref name="transport"/>) with the given
    /// arguments. A fresh <see cref="IServiceScope"/> is created from <paramref name="rootServices"/> per call so
    /// scoped services (e.g. a pooled EF Core <c>DbContext</c>) are managed correctly, and every registered
    /// <see cref="IDispatchScopeInitializer"/> seeds that scope from <paramref name="context"/>.
    /// </summary>
    /// <param name="dispatcher">The shared registry to route through.</param>
    /// <param name="transport">The transport surface to restrict routing to (e.g. <see cref="OperationTransports.Mcp"/>).</param>
    /// <param name="methodName">The operation name to invoke.</param>
    /// <param name="arguments">The operation arguments as a JSON object, or <see langword="null"/> for none.</param>
    /// <param name="rootServices">The application root service provider; a per-call scope is created from it.</param>
    /// <param name="serializerOptions">The options used to (de)serialize arguments and the result.</param>
    /// <param name="context">The values captured at the call boundary (e.g. the authenticated principal), or <see langword="null"/>.</param>
    /// <param name="ct">A cancellation token flowed into the handler.</param>
    /// <remarks>
    /// Unexpected handler exceptions are logged through the host's <see cref="ILoggerFactory"/> (resolved from
    /// <paramref name="rootServices"/>, like the invoker's other collaborators) before being mapped to a JSON-RPC
    /// internal error carrying the configured <see cref="UnexpectedErrorOptions"/> message and reference — never
    /// propagated raw to the transport SDK.
    /// </remarks>
    public static Task<RpcToolResult> InvokeAsync(
        OperationDispatcher dispatcher,
        OperationTransports transport,
        string methodName,
        JsonElement? arguments,
        IServiceProvider rootServices,
        JsonSerializerOptions serializerOptions,
        DispatchScopeContext? context = null,
        CancellationToken ct = default) {
        return InvokeAsync(dispatcher, transport, methodName, arguments, rootServices, serializerOptions,
            context is null ? DefaultOptions : new RpcToolCallOptions { Context = context }, ct);
    }

    private static readonly RpcToolCallOptions DefaultOptions = new();

    /// <summary>
    /// Dispatches <paramref name="methodName"/> as <see cref="InvokeAsync(OperationDispatcher, OperationTransports, string, JsonElement?, IServiceProvider, JsonSerializerOptions, DispatchScopeContext?, CancellationToken)"/>
    /// does, with what <paramref name="options"/> adds: an explicit idempotency key and the telemetry system name.
    /// </summary>
    /// <param name="dispatcher">The shared registry to route through.</param>
    /// <param name="transport">The transport surface to restrict routing to (e.g. <see cref="OperationTransports.Agent"/>).</param>
    /// <param name="methodName">The operation name to invoke.</param>
    /// <param name="arguments">The operation arguments as a JSON object, or <see langword="null"/> for none.</param>
    /// <param name="rootServices">The application root service provider; a per-call scope is created from it.</param>
    /// <param name="serializerOptions">The options used to (de)serialize arguments and the result.</param>
    /// <param name="options">The call's context, idempotency key and telemetry system.</param>
    /// <param name="ct">A cancellation token flowed into the handler.</param>
    public static async Task<RpcToolResult> InvokeAsync(
        OperationDispatcher dispatcher,
        OperationTransports transport,
        string methodName,
        JsonElement? arguments,
        IServiceProvider rootServices,
        JsonSerializerOptions serializerOptions,
        RpcToolCallOptions options,
        CancellationToken ct = default) {
        ArgumentNullException.ThrowIfNull(options);
        var startTimestamp = Stopwatch.GetTimestamp();
        var context = options.Context;
        var system = options.TelemetrySystem;

        if (!dispatcher.TryGetRoute(methodName, transport, out var route)) {
            // Unregistered names are unbounded caller input, so metrics use the same sentinel as JSON-RPC.
            using var unregisteredActivity = StartToolActivity(system, "_unregistered");
            RecordError(system, unregisteredActivity, "_unregistered", "-32601", "Method not found", startTimestamp);
            return new RpcToolResult { IsError = true, Text = $"Method not found: {methodName}", ErrorCode = -32601,
                ErrorData = new RpcErrorData { Code = RpcErrorCodes.MethodNotFound } };
        }

        using var activity = StartToolActivity(system, route.Name);

        await using var scope = rootServices.CreateDispatchScope(context);

        // Before the arguments are read (ADR-0286).
        if (await RefuseAsync((services, token) => route.AdmitAsync(services, null, token)).ConfigureAwait(false) is
            { } limited)
            return limited;

        object? requestObject;
        string invalidParamsText;
        object? invalidParamsData = null;
        try {
            // Omitted arguments are treated identically to `{}` and deserialized through the configured (source-gen)
            // resolver — reflection-free / Native-AOT-safe, and applies the request record's constructor defaults.
            requestObject = RpcRequestParams.Deserialize(arguments, route.RequestType, serializerOptions);
            invalidParamsText = "Could not construct request params";
        }
        catch (JsonException ex) {
            // The refused members and why (ADR-0130), not the serializer's message: that one names CLR types.
            var refusal = RpcRequestParams.Refusal(arguments, route.RequestType, serializerOptions, ex);
            requestObject = null;
            invalidParamsText = refusal.Message;
            invalidParamsData = refusal.Data.Data;
        }

        if (requestObject is null) {
            // A caller the operation would reject anyway must not learn its parameter requirements: answer with the
            // authentication/authorization error before reporting the payload.
            if (await RefuseAsync(route.EvaluateGateAsync).ConfigureAwait(false) is { } denied) return denied;

            RecordError(system, activity, route.Name, "-32602", "Invalid params", startTimestamp);
            return new RpcToolResult { IsError = true, Text = invalidParamsText, ErrorCode = -32602,
                ErrorData = new RpcErrorData { Code = RpcErrorCodes.InvalidParams, Data = invalidParamsData },
                ErrorKind = Abstractions.ErrorKind.Validation };
        }

        // Per-call idempotency key: the caller's explicit key (an agent runtime's tool-call id), else the tool arguments'
        // _meta (the batch-correct, transport-neutral location).
        if (route.Idempotent) {
            var idempotencyKey = options.IdempotencyKey;
            if (idempotencyKey is not null ||
                JsonRpcDispatcher.TryReadMetaIdempotencyKey(arguments, out idempotencyKey))
                scope.ServiceProvider.GetService<Abstractions.Idempotency.IIdempotencyKeySeed>()?.Seed(idempotencyKey);
        }

        var logger = rootServices.GetService<ILoggerFactory>()?.CreateLogger(typeof(RpcToolInvoker));

        Result<object> result;
        try {
            result = await route.InvokeAsync(requestObject, scope.ServiceProvider, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) {
            // Expected cancellation (e.g. the client disconnected). Rethrow so the transport bails quietly; do
            // not log it as an error or map it to a fabricated internal error.
            logger?.LogDebug("Tool {Method} canceled by the caller", methodName);
            throw;
        }
        catch (Exception ex) {
            // An unexpected handler exception must not propagate raw to the MCP SDK. Log it, record it on the
            // span, and answer the configured internal error (-32603), consistent with JsonRpcDispatcher.
            return Unexpected(system, ex, false, methodName, route.Name, scope.ServiceProvider, rootServices, activity,
                startTimestamp);
        }

        if (!result.IsSuccess) {
            var translator = scope.ServiceProvider.GetService<IAppErrorTranslator<RpcError>>()
                             ?? JsonRpcAppErrorTranslator.Default;
            var rpcError = translator.Translate(result.Error);
            RecordError(system, activity, route.Name, rpcError.Code.ToString(), rpcError.Message, startTimestamp);
            return new RpcToolResult {
                IsError = true,
                Text = rpcError.Message,
                ErrorCode = rpcError.Code,
                ErrorData = rpcError.Data,
                ErrorKind = result.Error.Kind
            };
        }

        // Serialize by the runtime result type, resolving its contract through the configured (source-gen)
        // resolver so this stays reflection-free and Native-AOT-safe.
        var text = result.Value is { } value
            ? JsonSerializer.Serialize(value, serializerOptions.GetTypeInfo(value.GetType()))
            : "{}";

        if (activity?.IsAllDataRequested == true) activity.SetTag("rpc.response.status_code", "OK");

        JsonRpcTelemetry.RecordRequest(
            route.Name, "OK", Stopwatch.GetElapsedTime(startTimestamp), system);
        return new RpcToolResult { IsError = false, Text = text };

        // What a check in front of the operation answers, or null when it lets the call in.
        async ValueTask<RpcToolResult?> RefuseAsync(Func<IServiceProvider, CancellationToken, ValueTask<AppError?>> check) {
            AppError? denial;
            try {
                denial = await check(scope.ServiceProvider, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) {
                throw;
            }
            catch (Exception ex) {
                return Unexpected(system, ex, true, methodName, route.Name, scope.ServiceProvider, rootServices, activity,
                    startTimestamp);
            }

            if (denial is null) return null;

            var error = (scope.ServiceProvider.GetService<IAppErrorTranslator<RpcError>>()
                         ?? JsonRpcAppErrorTranslator.Default).Translate(denial);
            RecordError(system, activity, route.Name, error.Code.ToString(), error.Message, startTimestamp);
            return new RpcToolResult { IsError = true, Text = error.Message, ErrorCode = error.Code, ErrorData = error.Data,
                ErrorKind = denial.Kind };
        }
    }

    // Both MCP catch sites answer through the configured unexpected-error options, so a tool call fails with the
    // same message, code and reference as the JSON-RPC and HTTP transports; the reference is logged with the
    // exception so support can match it.
    private static RpcToolResult Unexpected(string system, Exception ex, bool inAdmissionGate, string methodName, string operation,
        IServiceProvider scopeServices, IServiceProvider rootServices, Activity? activity, long startTimestamp) {
        var unexpected = UnexpectedErrorOptions.Describe(new UnexpectedErrorContext {
            Exception = ex, Transport = UnexpectedErrorTransports.Mcp, Operation = operation, Services = scopeServices
        });
        var logger = rootServices.GetService<ILoggerFactory>()?.CreateLogger(typeof(RpcToolInvoker));
        if (inAdmissionGate)
            logger?.LogError(ex, "Unhandled exception evaluating the admission of tool {Method} (reference {ErrorReference})",
                methodName, unexpected.Reference);
        else
            logger?.LogError(ex, "Unhandled exception invoking tool {Method} (reference {ErrorReference})", methodName,
                unexpected.Reference);
        activity?.AddEvent(new ActivityEvent("exception", tags: new ActivityTagsCollection {
            { "exception.type", ex.GetType().FullName },
            { "exception.message", ex.Message }
        }));
        if (activity?.IsAllDataRequested == true) activity.SetTag("elarion.error.reference", unexpected.Reference);
        RecordError(system, activity, operation, "-32603", ex.Message, startTimestamp);
        var error = RpcError.Unexpected(unexpected);
        return new RpcToolResult { IsError = true, Text = error.Message, ErrorCode = error.Code, ErrorData = error.Data };
    }

    private static Activity? StartToolActivity(string system, string method) {
        // Guard before interpolating: with no listener the name string would still be built every call.
        if (!JsonRpcTelemetry.Source.HasListeners()) return null;

        var activity = JsonRpcTelemetry.Source.StartActivity($"{system} {method}", ActivityKind.Server);
        if (activity?.IsAllDataRequested == true) {
            activity.SetTag("rpc.system.name", system);
            activity.SetTag("rpc.method", method);
        }

        return activity;
    }

    private static void RecordError(string system, Activity? activity, string method, string statusCode,
        string description, long startTimestamp) {
        if (activity?.IsAllDataRequested == true) {
            activity.SetTag("rpc.response.status_code", statusCode);
            activity.SetTag("error.type", statusCode);
            activity.SetStatus(ActivityStatusCode.Error, description);
        }

        JsonRpcTelemetry.RecordRequest(
            method, statusCode, Stopwatch.GetElapsedTime(startTimestamp), system);
    }
}
