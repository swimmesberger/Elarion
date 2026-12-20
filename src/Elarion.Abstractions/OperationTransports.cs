namespace Elarion.Abstractions;

/// <summary>
/// Selects which name-routed transports expose a <see cref="OperationAttribute"/> handler. These transports share
/// a single operation name, so a handler declares (or infers) the name once and chooses its surfaces here. REST
/// is a separate opt-in via <c>[HttpEndpoint]</c> because it needs its own route, verb, and parameter binding.
/// </summary>
[Flags]
public enum OperationTransports {
    /// <summary>
    /// Expose the handler on the operation wire: its own URL under the prefix the host maps the operations at
    /// (<c>POST /rpc/{operation}</c>, and <c>QUERY</c> for a query).
    /// </summary>
    Rpc = 1,

    /// <summary>Expose the handler as an MCP tool.</summary>
    Mcp = 2,

    /// <summary>
    /// Expose the handler to bidirectional connection adapters (ADR-0053). Deliberately one flag for every
    /// adapter (SignalR, WebSocket, TCP, …): "callable over a live connection" is the semantic exposure
    /// decision; which framing carries it is not — an app that must distinguish adapters is hosting two
    /// conversations, not two flags.
    /// </summary>
    Connection = 4,

    /// <summary>
    /// Offer the handler to agents (ADR-0207): an agent's tool selection may pick it, and it then runs as the signed-in
    /// user the agent acts for. Which operations an agent gets is its tool selection; this flag only says whether the
    /// operation may be one. Exclude it, as for MCP, to keep an operation away from every agent.
    /// </summary>
    Agent = 8,

    /// <summary>Expose the handler over every name-routed transport. This is the default.</summary>
    All = Rpc | Mcp | Connection | Agent
}
