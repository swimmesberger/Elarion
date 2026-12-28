using System.Text;
using Microsoft.CodeAnalysis.CSharp;

namespace Elarion.Generators;

/// <summary>
/// Shared emission for the reflection-free MCP metadata table (<c>RpcMcpMethodMetadata[]</c>), consumed by
/// <see cref="AppModuleDiscoveryGenerator"/> (per-module <c>Get{Module}McpMetadata</c> + the gated
/// <c>GetMcpMetadata</c> aggregate). Only entries on MCP or on agents (ADR-0207) are emitted; each carries its
/// transports, so the MCP server lists its own and an agent's catalogue its own.
/// </summary>
internal static class McpMetadataEmission {
    public const string Ns = "global::Elarion.JsonRpc.Mcp";

    /// <summary>Returns whether any entry is exposed on the MCP surface or to agents.</summary>
    public static bool AnyMcp(IEnumerable<RpcMethodEmission.Model> entries) {
        foreach (var entry in entries)
            if (Describes(entry))
                return true;

        return false;
    }

    /// <summary>
    /// Emits <c>RpcMcpMethodMetadata</c> object-initializer elements (each with a trailing comma) for the
    /// MCP-surfaced entries, indented by <paramref name="indent"/>. Each names its module and client tag keys, which a
    /// tool selection chooses by (ADR-0234).
    /// </summary>
    public static void AppendElements(
        StringBuilder sb, IEnumerable<RpcMethodEmission.Model> entries, string indent, string? module) {
        foreach (var entry in entries) {
            if (!Describes(entry))
                continue;

            sb.AppendLine($"{indent}new {Ns}.RpcMcpMethodMetadata");
            sb.AppendLine($"{indent}{{");
            sb.AppendLine($"{indent}    MethodName = {Literal(entry.MethodName)},");
            // Only an agent-only entry names its transports; an MCP entry keeps the default (Mcp), so the MCP table of
            // an application without agent-only operations is unchanged.
            if (!entry.OnMcp)
                sb.AppendLine($"{indent}    Transports = global::Elarion.Abstractions.OperationTransports.Agent,");
            else if (entry.OnAgent)
                sb.AppendLine(
                    $"{indent}    Transports = global::Elarion.Abstractions.OperationTransports.Mcp | global::Elarion.Abstractions.OperationTransports.Agent,");
            sb.AppendLine($"{indent}    RequestType = typeof({entry.RequestTypeFqn}),");
            if (module is not null)
                sb.AppendLine($"{indent}    Module = {Literal(module)},");
            if (TagKeys(entry) is { Length: > 0 } tags)
                sb.AppendLine($"{indent}    Tags = new string[] {{ {tags} }},");
            if (entry.ToolName is not null)
                sb.AppendLine($"{indent}    ToolName = {Literal(entry.ToolName)},");
            if (!entry.Aliases.IsEmpty)
                sb.AppendLine($"{indent}    Aliases = {RpcMethodEmission.AliasesExpression(entry)},");
            if (entry.Description is not null)
                sb.AppendLine($"{indent}    Description = {Literal(entry.Description)},");
            if (entry.Parameters.Count > 0) {
                sb.AppendLine($"{indent}    Parameters = new {Ns}.RpcMcpParameterDescriptor[]");
                sb.AppendLine($"{indent}    {{");
                foreach (var parameter in entry.Parameters)
                    sb.AppendLine(
                        $"{indent}        new {Ns}.RpcMcpParameterDescriptor({Literal(parameter.PropertyName)}, {Literal(parameter.Description)}),");

                sb.AppendLine($"{indent}    }},");
            }

            sb.AppendLine($"{indent}}},");
        }
    }

    /// <summary>
    /// Emits one <c>DeclaredOperation</c> object-initializer element (with a trailing comma) for every entry, on a tool
    /// surface or not, so a tool selection is checked against everything the composition declares (ADR-0234).
    /// </summary>
    public static void AppendDeclarations(
        StringBuilder sb, IEnumerable<RpcMethodEmission.Model> entries, string indent, string? module) {
        foreach (var entry in entries) {
            sb.Append($"{indent}new {Ns}.DeclaredOperation {{ Name = {Literal(entry.MethodName)}");
            if (module is not null)
                sb.Append($", Module = {Literal(module)}");
            sb.Append($", Transports = {RpcMethodEmission.TransportsExpression(entry)}");
            if (TagKeys(entry) is { Length: > 0 } tags)
                sb.Append($", Tags = new string[] {{ {tags} }}");
            sb.AppendLine(" },");
        }
    }

    private static string TagKeys(RpcMethodEmission.Model entry) {
        return entry.Client is { Tags.IsEmpty: false } client
            ? string.Join(", ", client.Tags.Select(static tag => Literal(tag.Key)))
            : string.Empty;
    }

    private static bool Describes(RpcMethodEmission.Model entry) {
        return entry.OnMcp || entry.OnAgent;
    }

    private static string Literal(string value) {
        return SymbolDisplay.FormatLiteral(value, true);
    }
}
