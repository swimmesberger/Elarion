using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using Elarion.Abstractions;
using Elarion.Abstractions.Dispatch;
using Elarion.Abstractions.Idempotency;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Elarion.JsonRpc;

/// <summary>
/// The JSON-RPC 2.0 <b>transport adapter</b> over the transport-neutral <see cref="OperationDispatcher"/> (the named
/// bus). It owns the JSON-RPC concerns — envelope validation, JSON param deserialization, <see cref="Result{T}"/> →
/// <see cref="RpcError"/> mapping, and OpenTelemetry spans (per the
/// <see href="https://opentelemetry.io/docs/specs/semconv/rpc/json-rpc/">JSON-RPC semantic conventions</see>) —
/// and serves only the operations of its transport, <see cref="OperationTransports.Rpc"/> unless a host
/// says otherwise. Routing and handler invocation (the full decorator pipeline) live in the shared registry, so MCP and
/// other transports reuse the same routes.
/// </summary>
public sealed class JsonRpcDispatcher {
    private readonly OperationDispatcher _registry;
    private readonly JsonSerializerOptions _jsonOptions;
    private readonly ILogger<JsonRpcDispatcher>? _logger;
    private readonly OperationTransports _transport;

    /// <summary>
    /// Initializes a dispatcher over its own fresh <see cref="OperationDispatcher"/> — for manual wiring or tests.
    /// Register operations with <see cref="MapDelegate{TRequest,TResponse}"/> or <see cref="Map{TRequest,TResponse}"/>.
    /// </summary>
    public JsonRpcDispatcher(JsonSerializerOptions jsonOptions, ILogger<JsonRpcDispatcher>? logger = null)
        : this(new OperationDispatcher(), jsonOptions, logger) {
    }

    /// <summary>Initializes a dispatcher over a shared <see cref="OperationDispatcher"/> (the host path).</summary>
    /// <param name="registry">The operations.</param>
    /// <param name="jsonOptions">The JSON of parameters and results.</param>
    /// <param name="logger">The log.</param>
    /// <param name="transport">
    /// The transport whose operations are served: <see cref="OperationTransports.Connection"/> for a dispatcher behind a
    /// socket.
    /// </param>
    public JsonRpcDispatcher(
        OperationDispatcher registry, JsonSerializerOptions jsonOptions, ILogger<JsonRpcDispatcher>? logger = null,
        OperationTransports transport = OperationTransports.Rpc) {
        ArgumentNullException.ThrowIfNull(registry);
        _transport = transport;
        _registry = registry;
        _jsonOptions = jsonOptions;
        _logger = logger;
    }

    /// <summary>The serializer options this dispatcher uses for request deserialization and response serialization.</summary>
    public JsonSerializerOptions JsonOptions => _jsonOptions;

    /// <summary>The underlying transport-neutral registry (shared with other transports).</summary>
    public OperationDispatcher Registry => _registry;

    /// <summary>Registers a DI-resolved handler on the underlying registry (convenience forwarder).</summary>
    public JsonRpcDispatcher Map<TRequest, TResponse>(
        string methodName,
        OperationTransports transports = OperationTransports.All,
        bool idempotent = false,
        IReadOnlyList<ErrorContract>? errors = null,
        OperationClientMetadata? client = null)
        where TRequest : class {
        _registry.Map<TRequest, TResponse>(methodName, transports, idempotent, errors, client);
        return this;
    }

    /// <summary>Registers a delegate-backed handler on the underlying registry (convenience forwarder, for tests/manual wiring).</summary>
    public JsonRpcDispatcher MapDelegate<TRequest, TResponse>(
        string methodName,
        Func<TRequest, IServiceProvider, CancellationToken, ValueTask<Result<TResponse>>> handler,
        OperationTransports transports = OperationTransports.All,
        bool idempotent = false,
        IReadOnlyList<ErrorContract>? errors = null,
        OperationClientMetadata? client = null)
        where TRequest : class {
        _registry.MapDelegate(methodName, handler, transports, idempotent, errors, client);
        return this;
    }

    /// <summary>
    /// Dispatches a single JSON-RPC request to the matching JSON-RPC-flagged route.
    /// Creates a <c>SERVER</c> span with OTel JSON-RPC semantic convention attributes.
    /// </summary>
    public async Task<JsonRpcResponse> DispatchAsync(
        JsonRpcRequest request,
        IServiceProvider scopeProvider,
        CancellationToken ct) {
        var startTimestamp = Stopwatch.GetTimestamp();

        if (request.IsInvalidEnvelope) {
            using var invalidEnvelopeActivity = StartRequestActivity(request, "_invalid");
            RecordError(invalidEnvelopeActivity, "_invalid", "-32600", "Invalid request", "invalid-envelope",
                startTimestamp);
            return JsonRpcResponse.InvalidRequest(request);
        }

        if (string.IsNullOrWhiteSpace(request.Method)) {
            using var missingMethodActivity = StartRequestActivity(request, "_invalid");
            RecordError(missingMethodActivity, "_invalid", "-32600", "Invalid request", "missing-method",
                startTimestamp);
            return JsonRpcResponse.InvalidRequest(request);
        }

        if (request.Jsonrpc != "2.0") {
            using var invalidProtocolActivity = StartRequestActivity(request, "_invalid");
            RecordError(invalidProtocolActivity, "_invalid", "-32600", "Invalid request", "invalid-protocol",
                startTimestamp);
            return JsonRpcResponse.InvalidRequest(request);
        }

        if (!_registry.TryGetRoute(request.Method, _transport, out var route)) {
            using var unregisteredMethodActivity = StartRequestActivity(request, "_unregistered");
            RecordError(unregisteredMethodActivity, "_unregistered", "-32601", "Method not found", "method-not-found",
                startTimestamp);
            return JsonRpcResponse.MethodNotFound(request);
        }

        var method = route.Name;
        using var activity = StartRequestActivity(request, method);

        _logger?.LogDebug("Dispatching JSON-RPC method {Method} (id={Id})", request.Method, request.Id);

        try {
            // Before the params are read (ADR-0286); each call of a batch is one.
            if (await route.AdmitAsync(scopeProvider, null, ct).ConfigureAwait(false) is { } limited)
                return Refuse(request, limited, scopeProvider, activity, method, startTimestamp);

            // Omitted params are treated identically to `params: {}` and deserialized through the configured
            // (source-gen) resolver — reflection-free / Native-AOT-safe, and applies the request record's
            // constructor defaults (an all-optional positional record has no parameterless constructor).
            object? requestObject;
            try {
                requestObject = RpcRequestParams.Deserialize(request.Params, route.RequestType, _jsonOptions);
            }
            catch (JsonException ex) {
                // A caller the operation would reject anyway must not learn its parameter requirements: answer
                // with the authentication/authorization error (-32001/-32005) before reporting the payload.
                if (await DenyUnadmittedAsync(request, route, scopeProvider, activity, method, startTimestamp, ct)
                        .ConfigureAwait(false) is { } denied)
                    return denied;

                _logger?.LogWarning(ex, "JSON-RPC {Method} — invalid params (deserialization failed)", request.Method);
                RecordError(activity, method, "-32602", "Invalid params", "invalid-params", startTimestamp);
                return JsonRpcResponse.FromError(request,
                    RpcRequestParams.Refusal(request.Params, route.RequestType, _jsonOptions, ex));
            }

            if (requestObject is null) {
                if (await DenyUnadmittedAsync(request, route, scopeProvider, activity, method, startTimestamp, ct)
                        .ConfigureAwait(false) is { } denied)
                    return denied;

                RecordError(activity, method, "-32602", "Invalid params", "invalid-params", startTimestamp);
                return JsonRpcResponse.FromError(request, RpcError.InvalidParams("Could not construct request params"));
            }

            // Per-call idempotency key: an idempotent operation carries its key at params._meta (batch-correct);
            // seed the scope directly (overriding any transport-boundary key) before dispatch.
            if (route.Idempotent && TryReadMetaIdempotencyKey(request.Params, out var idempotencyKey))
                scopeProvider.GetService<IIdempotencyKeySeed>()?.Seed(idempotencyKey);

            var result = await route.InvokeAsync(requestObject, scopeProvider, ct).ConfigureAwait(false);

            if (result.IsSuccess) {
                _logger?.LogDebug("JSON-RPC {Method} succeeded", request.Method);
                RecordSuccess(activity, method, startTimestamp);
                return JsonRpcResponse.Success(request, result.Value);
            }

            var translator = scopeProvider.GetService<IAppErrorTranslator<RpcError>>() ??
                             JsonRpcAppErrorTranslator.Default;
            var rpcError = translator.Translate(result.Error);
            var errorCode = rpcError.Code.ToString();
            _logger?.LogWarning(
                "JSON-RPC {Method} returned application error {Code}: {Message}",
                request.Method, rpcError.Code, rpcError.Message);
            RecordError(activity, method, errorCode, rpcError.Message, "application-error", startTimestamp);
            return JsonRpcResponse.FromError(request, rpcError);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) {
            // The caller aborted (e.g. a client disconnect). This is expected, not an internal error: do not log
            // it as an error and do not fabricate a response — the endpoint will not write into the aborted
            // request. Rethrow so the transport can bail quietly and no telemetry error is recorded.
            _logger?.LogDebug("JSON-RPC {Method} canceled by the caller (request aborted)", request.Method);
            throw;
        }
        catch (JsonException ex) {
            _logger?.LogWarning(ex, "JSON-RPC {Method} — invalid params (deserialization failed)", request.Method);
            RecordError(activity, method, "-32602", "Invalid params", "invalid-params", startTimestamp);
            return JsonRpcResponse.FromError(request, RpcError.InvalidParams("Invalid params: could not deserialize"));
        }
        catch (Exception ex) {
            // The outermost catch for this transport: it sits outside every handler decorator, so an exception from
            // the authorization, validation or audit decorator gets the same configured answer as the handler's own.
            var unexpected = UnexpectedErrorOptions.Describe(new UnexpectedErrorContext {
                Exception = ex, Transport = UnexpectedErrorTransports.JsonRpc, Operation = method,
                Services = scopeProvider
            });
            _logger?.LogError(ex, "Unhandled exception dispatching JSON-RPC method {Method} (reference {ErrorReference})",
                request.Method, unexpected.Reference);
            activity?.AddEvent(new ActivityEvent("exception", tags: new ActivityTagsCollection {
                { "exception.type", ex.GetType().FullName },
                { "exception.message", ex.Message }
            }));
            if (activity?.IsAllDataRequested == true) {
                activity.SetTag("rpc.response.status_code", "-32603");
                activity.SetTag("error.type", "-32603");
                activity.SetTag("jsonrpc.error.phase", "dispatch");
                activity.SetTag("elarion.error.reference", unexpected.Reference);
                activity.SetStatus(ActivityStatusCode.Error, ex.Message);
            }

            JsonRpcTelemetry.RecordRequest(method, "-32603", Stopwatch.GetElapsedTime(startTimestamp));
            return JsonRpcResponse.FromError(request, RpcError.Unexpected(unexpected));
        }
    }

    /// <summary>
    /// Runs the handler's request-independent admission gate after the payload failed to bind. Returns the
    /// translated authentication/authorization error response when the caller is not admitted, otherwise
    /// <see langword="null"/> so the caller reports the payload error.
    /// </summary>
    private async Task<JsonRpcResponse?> DenyUnadmittedAsync(
        JsonRpcRequest request, OperationRoute route, IServiceProvider scopeProvider, Activity? activity, string method,
        long startTimestamp, CancellationToken ct) {
        var denial = await route.EvaluateGateAsync(scopeProvider, ct).ConfigureAwait(false);
        return denial is null ? null : Refuse(request, denial, scopeProvider, activity, method, startTimestamp);
    }

    private JsonRpcResponse Refuse(JsonRpcRequest request, AppError denial, IServiceProvider scopeProvider,
        Activity? activity, string method, long startTimestamp) {
        var translator = scopeProvider.GetService<IAppErrorTranslator<RpcError>>() ?? JsonRpcAppErrorTranslator.Default;
        var rpcError = translator.Translate(denial);
        _logger?.LogWarning(
            "JSON-RPC {Method} denied before params were validated: {Code}: {Message}",
            request.Method, rpcError.Code, rpcError.Message);
        RecordError(activity, method, rpcError.Code.ToString(), rpcError.Message, "application-error", startTimestamp);
        return JsonRpcResponse.FromError(request, rpcError);
    }

    /// <summary>
    /// Reads the idempotency key from a request's <c>params._meta</c> (the framework-owned
    /// <see cref="IdempotencyKeyNames.MetaKey"/>), the batch-correct per-call location.
    /// </summary>
    internal static bool TryReadMetaIdempotencyKey(JsonElement? paramsElement, [NotNullWhen(true)] out string? key) {
        key = null;
        if (paramsElement is not { ValueKind: JsonValueKind.Object } parameters ||
            !parameters.TryGetProperty("_meta", out var meta) || meta.ValueKind != JsonValueKind.Object ||
            !meta.TryGetProperty(IdempotencyKeyNames.MetaKey, out var value) || value.ValueKind != JsonValueKind.String)
            return false;

        var candidate = value.GetString();
        if (string.IsNullOrWhiteSpace(candidate)) return false;

        key = candidate;
        return true;
    }

    /// <summary>Freezes the underlying registry; must be called once after all registrations and before dispatch.</summary>
    public JsonRpcDispatcher Freeze() {
        _registry.Freeze();
        return this;
    }

    /// <summary>Returns the JSON-RPC-exposed method names (for diagnostics/schema export).</summary>
    public IReadOnlyCollection<string> MethodNames =>
        _registry.RoutesFor(_transport).Select(static route => route.Name).ToArray();

    /// <summary>Returns the request type for a given JSON-RPC method name (for schema export).</summary>
    public Type? GetRequestType(string methodName) {
        return _registry.TryGetRoute(methodName, _transport, out var route) ? route.RequestType : null;
    }

    /// <summary>
    /// Returns all JSON-RPC-exposed methods with their request and response types and declared error contract.
    /// Used by schema export to ensure the same methods as the runtime dispatcher.
    /// </summary>
    public IReadOnlyList<(string MethodName, Type RequestType, Type ResponseType, bool Idempotent,
            IReadOnlyList<ErrorContract> Errors)>
        GetRegisteredMethods() {
        return _registry.RoutesFor(_transport)
            .OrderBy(static route => route.Name, StringComparer.Ordinal)
            .Select(static route => (route.Name, route.RequestType, route.ResponseType, route.Idempotent,
                route.Errors ?? (IReadOnlyList<ErrorContract>)[]))
            .ToList();
    }

    /// <summary>
    /// Returns every JSON-RPC-exposed route in ordinal name order — the same routes the dispatcher serves, with their
    /// full metadata. Used by schema export.
    /// </summary>
    public IReadOnlyList<OperationRoute> GetRegisteredRoutes() {
        return _registry.RoutesFor(_transport)
            .OrderBy(static route => route.Name, StringComparer.Ordinal)
            .ToList();
    }

    internal static void RecordEndpointError(Activity? activity, string method, string statusCode, string description,
        string phase, long startTimestamp) {
        RecordEndpointErrorCore(activity, JsonRpcTelemetry.NormalizeMethod(method), statusCode, description, phase,
            startTimestamp);
    }

    private static void RecordEndpointErrorCore(Activity? activity, string method, string statusCode,
        string description, string phase, long startTimestamp) {
        if (activity?.IsAllDataRequested == true) {
            activity.SetTag("rpc.system.name", "jsonrpc");
            activity.SetTag("rpc.method", method);
        }

        RecordError(activity, method, statusCode, description, phase, startTimestamp);
    }

    private static Activity? StartRequestActivity(JsonRpcRequest request, string method) {
        // Guard before interpolating: with no listener the name string would still be built on every
        // dispatched request (the hot path). Tags already carry the method.
        if (!JsonRpcTelemetry.Source.HasListeners()) return null;

        var activity = JsonRpcTelemetry.Source.StartActivity(
            $"jsonrpc {method}",
            ActivityKind.Server);
        SetCommonActivityTags(activity, request, method);
        return activity;
    }

    private static void SetCommonActivityTags(Activity? activity, JsonRpcRequest request, string method) {
        if (activity?.IsAllDataRequested != true) return;

        activity.SetTag("rpc.system.name", "jsonrpc");
        activity.SetTag("rpc.method", method);
        activity.SetTag("jsonrpc.protocol.version", request.Jsonrpc == "2.0" ? "2.0" : "_invalid");
        if (request.Id is not null) activity.SetTag("jsonrpc.request.id", request.Id);

        if (request.BatchIndex is { } batchIndex) activity.SetTag("jsonrpc.batch.index", batchIndex);

        if (request.BatchSize is { } batchSize) activity.SetTag("jsonrpc.batch.size", batchSize);
    }

    private static void RecordSuccess(Activity? activity, string method, long startTimestamp) {
        if (activity?.IsAllDataRequested == true) {
            activity.SetTag("rpc.response.status_code", "OK");
            activity.SetTag("jsonrpc.outcome", "success");
        }

        RecordMetrics(method, "OK", startTimestamp);
    }

    private static void RecordError(Activity? activity, string method, string statusCode, string description,
        string phase, long startTimestamp) {
        if (activity?.IsAllDataRequested == true) {
            activity.SetTag("rpc.response.status_code", statusCode);
            activity.SetTag("jsonrpc.outcome", "error");
            activity.SetTag("jsonrpc.error.phase", phase);
            activity.SetTag("error.type", statusCode);
            activity.SetStatus(ActivityStatusCode.Error, description);
        }

        RecordMetrics(method, statusCode, startTimestamp);
    }

    private static void RecordMetrics(string method, string statusCode, long startTimestamp) {
        var elapsed = Stopwatch.GetElapsedTime(startTimestamp);
        JsonRpcTelemetry.RecordRequest(method, statusCode, elapsed);
    }
}
