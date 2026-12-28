using System.Text.Json;
using Elarion.Abstractions;
using Elarion.Abstractions.Dispatch;
using Elarion.Abstractions.Serialization;
using Elarion.AspNetCore.Mcp;
using Elarion.JsonRpc;
using Elarion.JsonRpc.Mcp;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

// A registration extension lives in the namespace of the type it extends (ADR-0189).
// ReSharper disable once CheckNamespace
namespace Microsoft.Extensions.DependencyInjection;

/// <summary>
/// Extension methods that expose Elarion <c>[Operation]</c> operations as an MCP server.
/// </summary>
/// <remarks>
/// MCP is an adapter over the shared <see cref="OperationDispatcher"/> (the named bus): its
/// <see cref="McpDispatcher"/> serves only the operations whose <c>[Operation(Transports = ...)]</c> includes
/// <c>Mcp</c>, and of those only the ones the host's tool selection chooses (ADR-0234). This lets a handler be MCP-only
/// (dispatchable here but absent from the operation wire and its schema) or on the operation wire only, while a "both"
/// handler is reachable from either surface — all from one registry.
/// <c>MapElarionOperations</c> is never required. The endpoint is mapped by
/// <see cref="Microsoft.AspNetCore.Builder.ElarionMcpEndpointRouteBuilderExtensions.MapElarionMcp"/>.
/// </remarks>
public static class ElarionMcpServiceExtensions {
    /// <summary>
    /// Registers an MCP server (Streamable HTTP) whose tools are the MCP-exposed operations in the generated
    /// <paramref name="metadata"/> table, backed by an <see cref="McpDispatcher"/> over the host's
    /// <see cref="OperationDispatcher"/>. A host gets it from <c>builder.AddElarion()</c> when a composed module has an
    /// MCP operation, configured with <c>UseMcp</c>; call it directly only in a host composed by hand.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="metadata">The generated MCP metadata table.</param>
    /// <param name="configure">
    /// Configures the server identity and behavior. <see cref="ElarionMcpOptions.ServerName"/> and a tool selection
    /// (<see cref="ElarionMcpOptions.Tools"/>) are required.
    /// </param>
    /// <returns>The underlying <see cref="IMcpServerBuilder"/> for further composition (e.g. auth filters).</returns>
    /// <exception cref="InvalidOperationException">The server name is missing, or the tool selection chooses nothing.</exception>
    public static IMcpServerBuilder AddElarionMcp(
        this IServiceCollection services,
        IRpcMcpMetadataSource metadata,
        Action<ElarionMcpOptions> configure) {
        return services.AddElarionMcpCore(metadata, configure);
    }

    private static IMcpServerBuilder AddElarionMcpCore(
        this IServiceCollection services,
        IRpcMcpMetadataSource metadata,
        Action<ElarionMcpOptions> configure) {
        ArgumentNullException.ThrowIfNull(metadata);
        ArgumentNullException.ThrowIfNull(configure);

        var options = new ElarionMcpOptions();
        configure(options);
        if (string.IsNullOrWhiteSpace(options.ServerName))
            throw new InvalidOperationException(
                $"{nameof(ElarionMcpOptions)}.{nameof(ElarionMcpOptions.ServerName)} must be set.");
        if (options.Tools.IsEmpty)
            throw new InvalidOperationException(NoSelection);

        services.AddElarionJson();
        services.AddSingleton(options);
        services.AddSingleton(sp => new McpDispatcher(
            sp.GetRequiredService<OperationDispatcher>(),
            sp.GetRequiredService<IElarionJsonSerialization>().Options));

        var builder = services
            .AddMcpServer(server => server.ServerInfo = new Implementation {
                Name = options.ServerName,
                Version = options.ServerVersion
            })
            .WithHttpTransport();

        // Tool input schemas are built lazily from the canonical serializer options so they see every JSON
        // contributor (modules, the JSON-RPC envelope context) — which are only fully composed once the container
        // is built. Duplicate tool names are still detected eagerly here.
        var toolNamesSeen = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var method in McpMethods(metadata, options.Tools)) {
            var toolName = method.ToolName is { Length: > 0 } overridden
                ? overridden
                : options.ToolNameTransform(method.MethodName);
            if (!toolNamesSeen.TryAdd(toolName, method.MethodName))
                throw new InvalidOperationException(
                    $"MCP tool name '{toolName}' is produced by both '{toolNamesSeen[toolName]}' and '{method.MethodName}'. " +
                    $"Disambiguate via [McpTool(ToolName = ...)] or {nameof(ElarionMcpOptions)}.{nameof(ElarionMcpOptions.ToolNameTransform)}.");

            var capturedMethod = method;
            var capturedName = toolName;
            services.AddSingleton<McpServerTool>(sp =>
                BuildTool(capturedMethod, capturedName, sp.GetRequiredService<IElarionJsonSerialization>().Options,
                    options));
        }

        AnswerFormerToolNames(builder, McpMethods(metadata, options.Tools), toolNamesSeen, options);

        return builder;
    }

    // A client that read the tool list of an older release calls a renamed operation by its former tool name. The list does
    // not show it, so the server's own lookup misses it; this one runs after that lookup and before the call.
    private static void AnswerFormerToolNames(
        IMcpServerBuilder builder, IEnumerable<RpcMcpMethodMetadata> methods, Dictionary<string, string> toolNames,
        ElarionMcpOptions options) {
        var former = new Dictionary<string, McpServerTool>(StringComparer.Ordinal);
        foreach (var method in methods)
            foreach (var alias in method.Aliases) {
                var toolName = options.ToolNameTransform(alias);
                if (!toolNames.TryAdd(toolName, method.MethodName)) {
                    // A tool name that stayed when the operation was renamed.
                    if (toolNames[toolName] == method.MethodName) continue;

                    throw new InvalidOperationException(
                        $"MCP tool name '{toolName}' is produced by both '{toolNames[toolName]}' and '{alias}', a former name of "
                        + $"'{method.MethodName}'. Give one a [McpTool(ToolName = ...)], or remove the former name from its Aliases.");
                }

                // Called with the former name, so the dispatcher finds the operation by it and the call is counted.
                former[toolName] = new ElarionMcpServerTool(alias, new Tool { Name = toolName }, options.IncludeErrorDetails);
            }

        if (former.Count == 0) return;

        builder.WithRequestFilters(filters => filters.AddCallToolFilter(next => (context, ct) => {
            if (context.MatchedPrimitive is null && context.Params?.Name is { } name && former.TryGetValue(name, out var tool))
                context.MatchedPrimitive = tool;
            return next(context, ct);
        }));
    }

    /// <summary>The start's message for a host that serves MCP and chooses no tool (ADR-0234).</summary>
    internal const string NoSelection =
        "The MCP server serves the operations the host chooses, and this host chooses none: name them with " +
        "UseMcp(mcp => mcp.Module(\"…\")), .Tag(\"…\") or .Operations(\"…\"), or do not reference Elarion.AspNetCore.Mcp.";

    // The generated table describes agent tools too (ADR-0207); the server lists only the entries that may be on MCP.
    internal static IEnumerable<RpcMcpMethodMetadata> McpMethods(IRpcMcpMetadataSource metadata) {
        return metadata.All.Where(static method => method.Transports.HasFlag(OperationTransports.Mcp));
    }

    // Of those, the server serves the ones the host's tool selection chooses (ADR-0234).
    internal static IEnumerable<RpcMcpMethodMetadata> McpMethods(IRpcMcpMetadataSource metadata, ToolSelection selection) {
        return McpMethods(metadata).Where(method => selection.Chooses(method.MethodName, method.Module, method.Tags));
    }

    /// <summary>Builds a single MCP tool (name + input schema) for one operation.</summary>
    internal static McpServerTool BuildTool(
        RpcMcpMethodMetadata method,
        string toolName,
        JsonSerializerOptions serializerOptions,
        ElarionMcpOptions options) {
        var inputSchema = RpcMcpInputSchema.Build(serializerOptions.GetTypeInfo(method.RequestType), method.Parameters);

        var protocolTool = new Tool {
            Name = toolName,
            Description = string.IsNullOrEmpty(method.Description) ? null : method.Description,
            InputSchema = inputSchema
        };

        return new ElarionMcpServerTool(method.MethodName, protocolTool, options.IncludeErrorDetails);
    }

    /// <summary>
    /// Builds the full MCP tool list eagerly with the given serializer options. The DI registration path defers this
    /// per tool (see <c>AddElarionMcpCore</c>); this overload stays for schema export and tests.
    /// </summary>
    internal static IReadOnlyList<McpServerTool> BuildTools(
        IRpcMcpMetadataSource metadata,
        JsonSerializerOptions serializerOptions,
        ElarionMcpOptions options) {
        var tools = new List<McpServerTool>();
        var toolNamesSeen = new Dictionary<string, string>(StringComparer.Ordinal);

        foreach (var method in McpMethods(metadata, options.Tools)) {
            var toolName = method.ToolName is { Length: > 0 } overridden
                ? overridden
                : options.ToolNameTransform(method.MethodName);

            // Fail fast on a duplicate tool name (e.g. "a.b" and "a_b" both → "a_b" under the default transform)
            // rather than letting it surface as a confusing MCP handshake error.
            if (!toolNamesSeen.TryAdd(toolName, method.MethodName))
                throw new InvalidOperationException(
                    $"MCP tool name '{toolName}' is produced by both '{toolNamesSeen[toolName]}' and '{method.MethodName}'. " +
                    $"Disambiguate via [McpTool(ToolName = ...)] or {nameof(ElarionMcpOptions)}.{nameof(ElarionMcpOptions.ToolNameTransform)}.");

            tools.Add(BuildTool(method, toolName, serializerOptions, options));
        }

        return tools;
    }
}
