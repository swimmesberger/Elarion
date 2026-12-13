using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using Elarion.Abstractions;
using Elarion.Abstractions.Dispatch;
using Elarion.Abstractions.Previews;
using Elarion.Abstractions.Serialization;
using Elarion.JsonRpc.Mcp;

namespace Elarion.Agents;

/// <summary>An operation an agent may call (ADR-0207): its tool name, description, input schema and kind.</summary>
public sealed record AgentTool {
    /// <summary>The name the model calls it by: the operation name with dots as underscores, unless overridden.</summary>
    public required string Name { get; init; }

    /// <summary>The operation it runs, for example <c>notes.create</c>.</summary>
    public required string Operation { get; init; }

    /// <summary>The description the model reads.</summary>
    public required string Description { get; init; }

    /// <summary>The JSON Schema of its arguments, with the request's DataAnnotations as keywords.</summary>
    public required JsonElement InputSchema { get; init; }

    /// <summary>Whether the operation is a query; a query changes nothing.</summary>
    public bool IsQuery { get; init; }

    /// <summary>Whether the operation is a previewable command (<see cref="IPreviewableRequest"/>).</summary>
    public bool IsPreviewable { get; init; }

    /// <summary>The codes of the failures the operation declares as decisions the person makes (<c>[RequiresDecision]</c>).</summary>
    public IReadOnlyList<string> DecisionCodes { get; init; } = [];
}

/// <summary>
/// The operations each agent may call (ADR-0207 decision 1): the operations whose transports include
/// <see cref="HandlerTransports.Agent"/>, chosen by the agent's selection.
/// </summary>
/// <remarks>
/// The descriptions come from the generated tool metadata, which describes MCP and agent tools alike; the input schema
/// is reflected from the request type as MCP's is (ADR-0207 decision 2). A catalogue is computed once per agent.
/// </remarks>
public sealed class AgentToolCatalog {
    private readonly HandlerDispatcher _dispatcher;
    private readonly IRpcMcpMetadataSource? _metadata;
    private readonly JsonSerializerOptions _json;
    private readonly ConcurrentDictionary<string, IReadOnlyList<AgentTool>> _byAgent = new(StringComparer.Ordinal);

    /// <summary>Creates the catalogue over the application's dispatcher.</summary>
    /// <param name="dispatcher">The application's handler dispatcher.</param>
    /// <param name="json">The framework's JSON options.</param>
    /// <param name="metadata">The generated tool metadata, or <see langword="null"/> when no operation has any.</param>
    public AgentToolCatalog(HandlerDispatcher dispatcher, IElarionJsonSerialization json,
        IRpcMcpMetadataSource? metadata = null) {
        _dispatcher = dispatcher;
        _metadata = metadata;
        _json = json.Options;
    }

    /// <summary>Returns the tools of an agent, ordered by name.</summary>
    /// <param name="agent">The agent.</param>
    /// <returns>Its tools; empty when its selection chooses nothing.</returns>
    /// <exception cref="InvalidOperationException">Two chosen operations get the same tool name.</exception>
    [UnconditionalSuppressMessage("Trimming", "IL2026",
        Justification = "Elarion.Agents is not AOT-compatible: tool schemas are reflected at run time (ADR-0207).")]
    [UnconditionalSuppressMessage("AOT", "IL3050",
        Justification = "Elarion.Agents is not AOT-compatible: tool schemas are reflected at run time (ADR-0207).")]
    public IReadOnlyList<AgentTool> For(AgentDefinition agent) {
        ArgumentNullException.ThrowIfNull(agent);
        return _byAgent.GetOrAdd(agent.Name, static (_, state) => state.Catalog.Build(state.Agent.Tools),
            (Catalog: this, Agent: agent));
    }

    [RequiresUnreferencedCode("Reflects the request types' JSON Schema.")]
    [RequiresDynamicCode("Reflects the request types' JSON Schema.")]
    private IReadOnlyList<AgentTool> Build(AgentToolSelection selection) {
        if (selection.IsEmpty)
            return [];

        var tools = new List<AgentTool>();
        var names = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var route in _dispatcher.RoutesFor(HandlerTransports.Agent).OrderBy(static r => r.Name, StringComparer.Ordinal)) {
            if (!Chooses(selection, route))
                continue;

            var metadata = _metadata?.Get(route.Name);
            var toolName = metadata?.ToolName is { Length: > 0 } overridden ? overridden : route.Name.Replace('.', '_');
            if (!names.TryAdd(toolName, route.Name))
                throw new InvalidOperationException(
                    $"The agent tool name '{toolName}' is produced by both '{names[toolName]}' and '{route.Name}'; give one a " +
                    "[McpHandler(ToolName = ...)], or leave one out of the agent's selection.");

            tools.Add(new AgentTool {
                Name = toolName,
                Operation = route.Name,
                Description = metadata?.Description ?? route.Name,
                InputSchema = RpcMcpInputSchema.Build(route.RequestType, _json, metadata?.Parameters ?? []),
                IsQuery = typeof(IQuery).IsAssignableFrom(route.RequestType),
                IsPreviewable = typeof(IPreviewableRequest).IsAssignableFrom(route.RequestType),
                DecisionCodes = route.Errors?.Where(static e => e.Decision is not null).Select(static e => e.Code).ToArray() ?? []
            });
        }

        return tools;
    }

    private static bool Chooses(AgentToolSelection selection, HandlerRoute route) {
        if (selection.Excluded.Contains(route.Name, StringComparer.Ordinal))
            return false;
        if (selection.Operations.Contains(route.Name, StringComparer.Ordinal))
            return true;
        if (route.Client?.Module is { } module && selection.Modules.Contains(module, StringComparer.Ordinal))
            return true;

        return route.Client?.Tags is { Count: > 0 } tags && selection.Tags.Any(tags.ContainsKey);
    }
}
