namespace Elarion.Abstractions;

/// <summary>
/// Optional MCP tool customization for a handler exposed on the MCP surface (i.e. its
/// <see cref="OperationAttribute.Transports"/> includes <see cref="OperationTransports.Mcp"/>). Purely additive:
/// when absent, the handler is exposed as an MCP tool with a name derived from its operation name.
/// Tool/parameter descriptions come from <see cref="System.ComponentModel.DescriptionAttribute"/>, not from
/// this attribute. To keep a handler off the MCP surface, set
/// <c>[Operation(..., Transports = OperationTransports.Rpc)]</c>. On a handler without <see cref="OperationAttribute"/> it
/// is the build error <c>ELAUTH019</c>; on an operation that MCP does not carry it is the warning <c>ELMCP003</c>.
/// </summary>
/// <example>
/// <code>
/// [Operation("clients.create")]
/// [McpTool(ToolName = "create_client")]
/// public sealed class CreateClient : IHandler&lt;CreateClient.Command, Result&lt;CreateClient.Response&gt;&gt; { ... }
/// </code>
/// </example>
[AttributeUsage(AttributeTargets.Class)]
public sealed class McpToolAttribute : Attribute {
    /// <summary>
    /// Overrides the MCP tool name. When <see langword="null"/> or empty, the tool name is derived from the
    /// operation name via the host's configured tool-name transform (e.g. <c>"clients.create"</c> → <c>"clients_create"</c>).
    /// </summary>
    public string? ToolName { get; init; }
}
