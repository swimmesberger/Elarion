using System.Runtime.CompilerServices;

// MCP builds its tool input schemas with the exporter's JSON Schema builder (RpcMcpInputSchema).
[assembly: InternalsVisibleTo("Elarion.JsonRpc")]
