namespace Elarion.Abstractions;

/// <summary>
/// Selects which transports that route by name may carry an <see cref="OperationAttribute"/> operation. These
/// transports share a single operation name, so an operation declares (or infers) the name once and chooses its
/// surfaces here. A route is a separate opt-in via <c>[HttpEndpoint]</c>, because it needs its own route, verb and
/// parameter binding; gRPC, a connection adapter, a custom transport and an endpoint of the host reach an operation by
/// its type, whatever its transports.
/// </summary>
/// <remarks>
/// A transport carries what it can. An operation that answers <see cref="ElarionStreamedFile"/>, and a stream operation
/// (<see cref="OperationAttribute"/> on an <see cref="IStreamHandler{TRequest,TItem}"/>), are carried by none of these
/// transports and need no flag to say so; naming one of them on such an operation is the build error <c>ELRPC005</c>.
/// </remarks>
[Flags]
public enum OperationTransports {
    /// <summary>
    /// Carried by no transport that routes by name. The operation keeps its name, its permission and its audit action,
    /// and is reached by its type: gRPC, a connection adapter, a custom transport, an endpoint of the host, or its route
    /// when it also has <c>[HttpEndpoint]</c>.
    /// </summary>
    None = 0,

    /// <summary>
    /// Carry the operation on the operation wire: its own URL under the prefix the host maps the operations at
    /// (<c>POST /rpc/{operation}</c>, and <c>QUERY</c> for a query).
    /// </summary>
    Rpc = 1,

    /// <summary>Carry the operation as an MCP tool.</summary>
    Mcp = 2,

    /// <summary>
    /// Carry the operation on bidirectional connection adapters (ADR-0053). Deliberately one flag for every
    /// adapter (SignalR, WebSocket, TCP, …): "callable over a live connection" is the semantic exposure
    /// decision; which framing carries it is not — an app that must distinguish adapters is hosting two
    /// conversations, not two flags.
    /// </summary>
    Connection = 4,

    /// <summary>
    /// Offer the operation to agents (ADR-0207): an agent's tool selection may pick it, and it then runs as the signed-in
    /// user the agent acts for. Which operations an agent gets is its tool selection; this flag only says whether the
    /// operation may be one. Exclude it, as for MCP, to keep an operation away from every agent.
    /// </summary>
    Agent = 8,

    /// <summary>Carry the operation on every transport that routes by name. This is the default.</summary>
    All = Rpc | Mcp | Connection | Agent
}
