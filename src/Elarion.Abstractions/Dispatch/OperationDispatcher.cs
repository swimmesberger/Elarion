using System.Collections.Frozen;
using Microsoft.Extensions.DependencyInjection;

namespace Elarion.Abstractions.Dispatch;

/// <summary>
/// The transport-neutral named request/reply dispatcher — a routing table of <see cref="OperationRoute"/>s
/// (name → handler) that any transport adapts. It owns routing and handler invocation (through the full
/// decorator pipeline, resolved from the call scope); it owns <b>no</b> serialization or wire format. JSON-RPC,
/// MCP, gRPC, a CLI, etc. are thin adapters that deserialize a payload into a route's
/// <see cref="OperationRoute.RequestType"/>, dispatch, and map the <see cref="Result{T}"/> onto their wire.
/// </summary>
/// <remarks>
/// <para>
/// Built once (typically by the generated bootstrapper, one <see cref="Map{TRequest,TResponse}"/> per
/// <c>[Operation]</c>), then <see cref="Freeze"/>d and shared across transports.
/// </para>
/// <para>
/// Every route <see cref="Map{TRequest,TResponse}"/> builds is a caller's entry (ADR-0245): it calls the operation
/// through its way in, <see cref="IOperation{TRequest,TResponse}"/> (ADR-0246), which checks who may call, the
/// operation permission and the permission ceiling included, wherever the dispatch is made, also from code of the
/// application.
/// </para>
/// </remarks>
public sealed class OperationDispatcher {
    private readonly Dictionary<string, OperationRoute> _building = new(StringComparer.OrdinalIgnoreCase);
    private FrozenDictionary<string, OperationRoute>? _frozen;
    // The routes by former name, apart from the others so no list of operations shows one. Each is the operation's route
    // with FormerName set.
    private FrozenDictionary<string, OperationRoute> _former = FrozenDictionary<string, OperationRoute>.Empty;

    private FrozenDictionary<string, OperationRoute> Routes =>
        _frozen ?? throw new InvalidOperationException("Call Freeze() after registering all handlers.");

    /// <summary>
    /// Registers the operation of <typeparamref name="TRequest"/> under <paramref name="name"/>: the route calls its way
    /// in, <see cref="IOperation{TRequest,TResponse}"/>, resolved from the call scope. Call before <see cref="Freeze"/>.
    /// </summary>
    /// <typeparam name="TRequest">The handler request type.</typeparam>
    /// <typeparam name="TResponse">The handler success value type.</typeparam>
    /// <param name="name">The operation name.</param>
    /// <param name="transports">The transports that expose the operation.</param>
    /// <param name="idempotent">Whether the handler is <c>[Idempotent]</c>.</param>
    /// <param name="errors">
    /// The failures the operation declares; <see langword="null"/> for a hand-wired route without a contract.
    /// </param>
    /// <param name="client">
    /// What a client may know before calling (evaluable requirements and tags), exported to the schema;
    /// <see langword="null"/> for none.
    /// </param>
    /// <param name="maxRequestBytes">
    /// The largest request body in bytes (<see cref="RequestLimitsAttribute"/>); <see langword="null"/> for no declared limit.
    /// </param>
    /// <param name="rateLimit">
    /// The rate limit policy the operation names (<see cref="RateLimitAttribute"/>); <see langword="null"/> for none.
    /// </param>
    /// <param name="aliases">
    /// The operation's former names (<see cref="OperationAttribute.Aliases"/>); <see langword="null"/> for none.
    /// </param>
    public OperationDispatcher Map<TRequest, TResponse>(
        string name,
        OperationTransports transports = OperationTransports.All,
        bool idempotent = false,
        IReadOnlyList<ErrorContract>? errors = null,
        OperationClientMetadata? client = null,
        long? maxRequestBytes = null,
        string? rateLimit = null,
        IReadOnlyList<string>? aliases = null)
        where TRequest : class {
        if (_frozen is not null)
            throw new InvalidOperationException("Cannot register handlers after Freeze() has been called.");
        if (_building.ContainsKey(name))
            throw new InvalidOperationException(
                $"An operation named '{name}' is already registered; operation names must be unique across the bus.");

        var contract = ErrorContractCheck.Create(name, errors);
        _building[name] = new OperationRoute(
            name,
            typeof(TRequest),
            typeof(TResponse),
            transports,
            async (request, serviceProvider, ct) => {
                // A transport is always a caller's entry (ADR-0245): it calls the way in, which checks who may call.
                var operation = serviceProvider.GetRequiredService<IOperation<TRequest, Result<TResponse>>>();
                var result = await operation.HandleAsync((TRequest)request, ct).ConfigureAwait(false);
                if (result.IsSuccess) return Result<object>.Success(result.Value!);

                contract?.Verify(result.Error, serviceProvider);
                return Result<object>.Failure(result.Error);
            },
            idempotent,
            errors,
            client) { MaxRequestBytes = maxRequestBytes, RateLimit = rateLimit, Aliases = aliases ?? [], ServiceType = typeof(IOperation<TRequest, Result<TResponse>>) };

        return this;
    }

    /// <summary>
    /// Registers a delegate-backed handler under <paramref name="name"/> — for manual wiring, a custom transport,
    /// or a test, without a DI-registered <see cref="IHandler{TRequest,TResponse}"/>. The delegate receives the
    /// call scope's <see cref="IServiceProvider"/> so it can still resolve dependencies if it wants.
    /// </summary>
    /// <remarks>
    /// The delegate is the route's way in: the dispatcher checks no caller for it. A delegate that sends an operation
    /// for a caller resolves its <see cref="IOperation{TRequest,TResponse}"/>, or <see cref="IOperationSender"/>. For the
    /// same reason only a transport that calls <see cref="OperationRoute.AdmitAsync"/> asks its rate limit policy.
    /// </remarks>
    public OperationDispatcher MapDelegate<TRequest, TResponse>(
        string name,
        Func<TRequest, IServiceProvider, CancellationToken, ValueTask<Result<TResponse>>> handler,
        OperationTransports transports = OperationTransports.All,
        bool idempotent = false,
        IReadOnlyList<ErrorContract>? errors = null,
        OperationClientMetadata? client = null,
        long? maxRequestBytes = null,
        string? rateLimit = null,
        IReadOnlyList<string>? aliases = null)
        where TRequest : class {
        if (_frozen is not null)
            throw new InvalidOperationException("Cannot register handlers after Freeze() has been called.");
        if (_building.ContainsKey(name))
            throw new InvalidOperationException(
                $"An operation named '{name}' is already registered; operation names must be unique across the bus.");

        var contract = ErrorContractCheck.Create(name, errors);
        _building[name] = new OperationRoute(
            name,
            typeof(TRequest),
            typeof(TResponse),
            transports,
            async (request, serviceProvider, ct) => {
                var result = await handler((TRequest)request, serviceProvider, ct).ConfigureAwait(false);
                if (result.IsSuccess) return Result<object>.Success(result.Value!);

                contract?.Verify(result.Error, serviceProvider);
                return Result<object>.Failure(result.Error);
            },
            idempotent,
            errors,
            client) { MaxRequestBytes = maxRequestBytes, RateLimit = rateLimit, Aliases = aliases ?? [] };

        return this;
    }

    /// <summary>
    /// Freezes the registry into a <see cref="FrozenDictionary{TKey,TValue}"/> for fast lookups. Must be called once
    /// after all <c>Map</c>/<c>MapDelegate</c> registrations and before any routing; reads throw until it is.
    /// </summary>
    /// <exception cref="InvalidOperationException">
    /// A former name (<see cref="OperationAttribute.Aliases"/>) is the name of an operation, or a former name of two.
    /// </exception>
    public OperationDispatcher Freeze() {
        if (_frozen is not null) return this;

        _former = FormerNames().ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);
        _frozen = _building.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);
        return this;
    }

    // Checked when every operation is known: a former name may be that of an operation registered later, of another module.
    private Dictionary<string, OperationRoute> FormerNames() {
        var former = new Dictionary<string, OperationRoute>(StringComparer.OrdinalIgnoreCase);
        foreach (var route in _building.Values)
            foreach (var alias in route.Aliases) {
                if (_building.TryGetValue(alias, out var present))
                    throw new InvalidOperationException(
                        $"The operation '{route.Name}' keeps the former name '{alias}', which is the name of the operation "
                        + $"'{present.Name}': a call under it would mean either. Remove it from the Aliases of '{route.Name}'.");
                if (!former.TryAdd(alias, route with { FormerName = alias }) && former[alias].Name != route.Name)
                    throw new InvalidOperationException(
                        $"The operations '{former[alias].Name}' and '{route.Name}' both keep the former name '{alias}': a call "
                        + "under it would mean either. Remove it from the Aliases of one.");
            }

        return former;
    }

    /// <summary>
    /// Looks up the route registered under <paramref name="name"/> (case-insensitive), or under a former name of the
    /// operation; <see cref="OperationRoute.FormerName"/> then says which.
    /// </summary>
    public bool TryGetRoute(string name, out OperationRoute route) {
        return Routes.TryGetValue(name, out route!) || _former.TryGetValue(name, out route!);
    }

    /// <summary>
    /// Looks up the route registered under <paramref name="name"/>, or under a former name of the operation, only when it
    /// is exposed on <paramref name="transport"/> — so a JSON-RPC call to an MCP-only operation reports "not found".
    /// </summary>
    public bool TryGetRoute(string name, OperationTransports transport, out OperationRoute route) {
        if (TryGetRoute(name, out route) && (route.Transports & transport) != 0) return true;

        route = null!;
        return false;
    }

    /// <summary>
    /// All registered routes, each once and under its present name — e.g. for schema export or a tool catalogue.
    /// </summary>
    public IReadOnlyCollection<OperationRoute> AllRoutes => Routes.Values;

    /// <summary>The routes exposed on <paramref name="transport"/> (the subset a given transport adapter serves).</summary>
    public IEnumerable<OperationRoute> RoutesFor(OperationTransports transport) {
        return Routes.Values.Where(route => (route.Transports & transport) != 0);
    }

    /// <summary>
    /// Dispatches <paramref name="request"/> to the handler registered under <paramref name="name"/>, in the
    /// given <paramref name="scope"/>; a former name of an operation finds it as well. Returns <see cref="AppError.NotFound"/> when no route matches — a
    /// name-routed transport that needs a distinct "method not found" wire code should check
    /// <see cref="TryGetRoute(string, out OperationRoute)"/> first.
    /// </summary>
    public ValueTask<Result<object>> DispatchAsync(
        string name, object request, IServiceProvider scope, CancellationToken ct) {
        if (!TryGetRoute(name, out var route))
            return ValueTask.FromResult(
                Result<object>.Failure(AppError.NotFound($"No handler is registered for '{name}'.")));

        return route.InvokeAsync(request, scope, ct);
    }
}
