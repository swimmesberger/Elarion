namespace Elarion.Abstractions;

/// <summary>
/// Exposes a handler class as a <b>named operation</b> on the name-routed transports (the operation wire, MCP, connections),
/// dispatched through the transport-neutral handler dispatcher. The class must also implement
/// <see cref="IHandler{TRequest, TResponse}"/>.
/// </summary>
/// <remarks>
/// The operation name is transport-neutral — declared once and shared by every name-routed transport. It is
/// <b>optional</b>: when omitted, the generator infers it by convention from the module and the handler/request
/// type name (e.g. module <c>Clients</c> + <c>CreateClient</c> → <c>clients.createClient</c>). Specify an
/// explicit name for stable public contracts. Use <see cref="Transports"/> to choose which transports expose
/// the handler. REST is a separate opt-in via <c>[HttpEndpoint]</c>. The handler's lifetime is not the operation's
/// concern: <see cref="HandlerScopeAttribute"/> sets it, on any handler.
/// </remarks>
/// <example>
/// <code>
/// [Operation]                                                     // inferred name; all name-routed transports (default)
/// public sealed class CreateClient(...) : IHandler&lt;CreateClient.Command, Result&lt;CreateClient.Response&gt;&gt; { ... }
///
/// [Operation("clients.list", Transports = OperationTransports.Rpc)]  // explicit name, operation wire only
/// public sealed class ListClients(...) : IHandler&lt;ListClients.Query, Result&lt;ListClients.Response&gt;&gt; { ... }
/// </code>
/// </example>
[AttributeUsage(AttributeTargets.Class)]
public sealed class OperationAttribute : Attribute {
    /// <summary>Creates the attribute with an inferred operation name.</summary>
    public OperationAttribute() {
    }

    /// <summary>Creates the attribute with an explicit operation name (e.g. <c>"clients.create"</c>).</summary>
    public OperationAttribute(string name) {
        Name = name;
    }

    /// <summary>
    /// The explicit operation name, or <see langword="null"/> to let the generator infer it by convention.
    /// </summary>
    public string? Name { get; }

    /// <summary>
    /// The name-routed transports that expose this handler. Defaults to <see cref="OperationTransports.All"/>
    /// (the operation wire, MCP, and connections).
    /// </summary>
    public OperationTransports Transports { get; init; } = OperationTransports.All;
}
