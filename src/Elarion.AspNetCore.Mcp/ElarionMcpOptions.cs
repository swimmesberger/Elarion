using Elarion.JsonRpc.Mcp;

namespace Elarion.AspNetCore.Mcp;

/// <summary>
/// Configuration for the Elarion MCP server. The server identity is application-supplied — no consuming-app
/// name is baked into the framework.
/// </summary>
/// <example>
/// <code>
/// builder.AddElarion(elarion => elarion.UseMcp(mcp => mcp
///     .Module("Billing")
///     .Tag("assistant")
///     .Except("invoices.purge")));
/// </code>
/// </example>
public sealed class ElarionMcpOptions {
    /// <summary>The MCP server name reported to clients. Must be set by the consumer.</summary>
    public string ServerName { get; set; } = "";

    /// <summary>The MCP server version reported to clients.</summary>
    public string ServerVersion { get; set; } = "1.0";

    /// <summary>The HTTP path the Streamable-HTTP MCP endpoint is mapped at. Defaults to <c>/mcp</c>.</summary>
    public string EndpointPath { get; set; } = "/mcp";

    /// <summary>
    /// Derives the MCP tool name from an operation name when no <c>[McpHandler(ToolName = ...)]</c> override
    /// is present. Defaults to replacing dots with underscores (e.g. <c>"clients.create"</c> → <c>"clients_create"</c>).
    /// </summary>
    public Func<string, string> ToolNameTransform { get; set; } = static methodName => methodName.Replace('.', '_');

    /// <summary>
    /// When <see langword="true"/> (default), failed tool calls include the JSON-RPC error code and data as
    /// structured content in addition to the error message.
    /// </summary>
    public bool IncludeErrorDetails { get; set; } = true;

    /// <summary>
    /// The operations the server serves as tools (ADR-0234), among those whose transports include
    /// <c>HandlerTransports.Mcp</c>. An operation the selection does not choose is neither listed nor callable, and a host
    /// that serves MCP without a selection fails its start. <see cref="Module"/>, <see cref="Tag"/>,
    /// <see cref="Operations"/> and <see cref="Except"/> add to it.
    /// </summary>
    public ToolSelection Tools { get; set; } = ToolSelection.None;

    /// <summary>Chooses every operation of a module that may be on MCP.</summary>
    /// <param name="module">The module's name.</param>
    /// <returns>The options.</returns>
    public ElarionMcpOptions Module(string module) {
        ArgumentException.ThrowIfNullOrEmpty(module);
        Tools = Tools with { Modules = [.. Tools.Modules, module] };
        return this;
    }

    /// <summary>Chooses every operation with a client tag (<c>[ClientTag]</c>) that may be on MCP.</summary>
    /// <param name="tag">The tag's key.</param>
    /// <returns>The options.</returns>
    public ElarionMcpOptions Tag(string tag) {
        ArgumentException.ThrowIfNullOrEmpty(tag);
        Tools = Tools with { Tags = [.. Tools.Tags, tag] };
        return this;
    }

    /// <summary>Chooses operations by name.</summary>
    /// <param name="operations">The operation names, for example <c>clients.search</c>.</param>
    /// <returns>The options.</returns>
    public ElarionMcpOptions Operations(params string[] operations) {
        ArgumentNullException.ThrowIfNull(operations);
        Tools = Tools with { Operations = [.. Tools.Operations, .. operations] };
        return this;
    }

    /// <summary>Leaves operations out, whatever chose them.</summary>
    /// <param name="operations">The operation names.</param>
    /// <returns>The options.</returns>
    public ElarionMcpOptions Except(params string[] operations) {
        ArgumentNullException.ThrowIfNull(operations);
        Tools = Tools with { Excluded = [.. Tools.Excluded, .. operations] };
        return this;
    }
}
