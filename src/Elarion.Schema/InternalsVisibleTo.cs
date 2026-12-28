using System.Runtime.CompilerServices;

// MCP builds its tool input schemas with the exporter's JSON Schema builder (RpcMcpInputSchema).
[assembly: InternalsVisibleTo("Elarion.JsonRpc")]

// The build tool compares the exported contracts with the released ones (ContractComparer).
[assembly: InternalsVisibleTo("dotnet-elarion-getrpcschema")]
[assembly: InternalsVisibleTo("Elarion.Tests")]
