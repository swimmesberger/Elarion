using Microsoft.Extensions.DependencyInjection;

namespace Elarion.Abstractions.Dispatch;

/// <summary>
/// A single named route in the transport-neutral handler dispatcher: a name bound to a handler, with the
/// request/response types a transport needs to (de)serialize, and a delegate that resolves the operation's way in,
/// <see cref="IOperation{TRequest,TResponse}"/>, and invokes it.
/// </summary>
/// <remarks>
/// The route carries no serialization or wire concern. A transport deserializes its wire payload into
/// <see cref="RequestType"/>, calls <see cref="InvokeAsync"/> with that instance, and maps the resulting
/// <see cref="Result{T}"/> (success value or <see cref="AppError"/>) onto its wire format. The same route is
/// reused by every name-routed transport (JSON-RPC, MCP, gRPC, a CLI, …).
/// </remarks>
public sealed record OperationRoute(
    string Name,
    // A transport deserializes its wire payload into RequestType through the configured (source-gen) JsonTypeInfo,
    // treating omitted params as an empty object — so an empty request needs no reflected parameterless
    // constructor and this type carries no trimming/AOT requirement on RequestType.
    Type RequestType,
    Type ResponseType,
    OperationTransports Transports,
    Func<object, IServiceProvider, CancellationToken, ValueTask<Result<object>>> InvokeAsync,
    // Whether the handler is [Idempotent] — carried as route metadata (like Transports) so the exported schema
    // can advertise it and a generated client can attach an idempotency key by default. Not used for routing.
    bool Idempotent = false,
    // The failures the operation declares (the cases of its result, ProducesError attributes plus the framework
    // behaviours attached to the handler), exported to the schema and verified at runtime by IErrorContractMonitor. Null on a hand-wired
    // route that declares no contract: its failures are neither exported nor checked.
    IReadOnlyList<ErrorContract>? Errors = null,
    // What a client may know before calling: its evaluable requirements and [ClientTag] hints, exported to the
    // schema. Null on a hand-wired route that declares none. Not used for routing or enforcement.
    OperationClientMetadata? Client = null) {
    /// <summary>
    /// The largest request the handler takes in bytes (<see cref="RequestLimitsAttribute"/>), or <see langword="null"/>
    /// when it declares none. A transport that reads a request body enforces it before it deserializes the request.
    /// </summary>
    public long? MaxRequestBytes { get; init; }

    /// <summary>
    /// The rate limit policy the operation names (<see cref="RateLimitAttribute"/>), or <see langword="null"/> when it names
    /// none. A transport asks it with <see cref="AdmitAsync"/>.
    /// </summary>
    public string? RateLimit { get; init; }

    /// <summary>
    /// The operation's former names (<see cref="OperationAttribute.Aliases"/>). The dispatcher finds the route under each
    /// as well; a list of operations shows <see cref="Name"/> only.
    /// </summary>
    public IReadOnlyList<string> Aliases { get; init; } = [];

    /// <summary>
    /// The former name the caller used, when <see cref="OperationDispatcher"/> found the route under one; otherwise
    /// <see langword="null"/>. <see cref="Name"/> is the present name either way, so whatever records the call by the
    /// route's name records it under the present one.
    /// </summary>
    public string? FormerName { get; init; }

    /// <summary>
    /// The service the route resolves from the call scope: the operation's way in,
    /// <see cref="IOperation{TRequest,TResponse}"/> of <see cref="RequestType"/> and a <see cref="Result{T}"/> of
    /// <see cref="ResponseType"/>, for a route <see cref="OperationDispatcher.Map{TRequest,TResponse}"/> built
    /// (ADR-0246); <see langword="null"/> for a route that calls a delegate. Closed where the generic arguments are
    /// known, so a check at start can ask the container whether it is registered without closing a type at run time.
    /// </summary>
    public Type? ServiceType { get; init; }

    /// <summary>
    /// Asks the rate limit policy of the operation (ADR-0286). A transport calls it as soon as it has the route and the
    /// scope the operation runs in, before it reads the arguments, and answers the error when there is one. Without a
    /// policy it answers at once. It also counts a call under a former name (<see cref="FormerName"/>).
    /// </summary>
    /// <param name="scope">The scope the operation runs in, seeded with the caller.</param>
    /// <param name="caller">
    /// The address the call came from, when the scope was not seeded with it; <see langword="null"/> keeps the scope's.
    /// </param>
    /// <param name="ct">A cancellation token.</param>
    /// <returns><see langword="null"/> when the call is let in.</returns>
    public ValueTask<AppError?> AdmitAsync(IServiceProvider scope, CallerAddress? caller, CancellationToken ct) {
        ArgumentNullException.ThrowIfNull(scope);
        // Counted here because every transport asks here. A dispatcher composed by hand may have no admission: it counts nothing.
        if (FormerName is { } formerName)
            scope.GetService<IOperationAdmission>()?.RecordFormerName(Name, formerName);

        return RateLimit is { } policy
            ? scope.GetRequiredService<IOperationAdmission>().AdmitAsync(RequestType, policy, Name, caller, ct)
            : default;
    }

    /// <summary>
    /// Evaluates the handler's request-independent admission check (see <see cref="IOperationGate"/>). A transport
    /// calls it when it could not bind the wire payload into <see cref="RequestType"/>, so the caller gets the
    /// authentication or authorization error rather than a payload error. <see langword="null"/> means admitted.
    /// </summary>
    public ValueTask<AppError?> EvaluateGateAsync(IServiceProvider scope, CancellationToken ct) {
        return OperationGates.EvaluateAsync(scope, RequestType, ct);
    }
}
