using System.Collections.Concurrent;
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

    /// <summary>
    /// The name the invoker calls the operation by when the model used a former tool name, so the call is counted under it;
    /// <see langword="null"/> otherwise.
    /// </summary>
    internal string? FormerOperation { get; init; }

    /// <summary>The description the model reads.</summary>
    public required string Description { get; init; }

    /// <summary>The JSON Schema of its arguments, with the request's DataAnnotations as keywords.</summary>
    public required JsonElement InputSchema { get; init; }

    /// <summary>Whether the operation is a query; a query changes nothing.</summary>
    public bool IsQuery { get; init; }

    /// <summary>Whether the operation is a previewable command (<see cref="IPreviewableRequest"/>).</summary>
    public bool IsPreviewable { get; init; }

    /// <summary>
    /// The failures the operation declares as decisions the person makes (<c>[RequiresDecision]</c>), by code, with their
    /// options' wire names and whether each item is decided on its own.
    /// </summary>
    public IReadOnlyDictionary<string, DecisionContract> Decisions { get; init; } =
        new Dictionary<string, DecisionContract>(StringComparer.Ordinal);
}

/// <summary>
/// The operations each agent may call (ADR-0207 decision 1): the operations whose transports include
/// <see cref="OperationTransports.Agent"/>, chosen by the agent's selection.
/// </summary>
/// <remarks>
/// The descriptions come from the generated tool metadata, which describes MCP and agent tools alike; the input schema
/// is reflected from the request type as MCP's is (ADR-0207 decision 2). A catalogue is computed once per agent.
/// </remarks>
public sealed class AgentToolCatalog {
    private readonly OperationDispatcher _dispatcher;
    private readonly IRpcMcpMetadataSource? _metadata;
    private readonly JsonSerializerOptions _json;
    private readonly ConcurrentDictionary<string, AgentTools> _byAgent = new(StringComparer.Ordinal);

    /// <summary>Creates the catalogue over the application's dispatcher.</summary>
    /// <param name="dispatcher">The application's handler dispatcher.</param>
    /// <param name="json">The framework's JSON options.</param>
    /// <param name="metadata">The generated tool metadata, or <see langword="null"/> when no operation has any.</param>
    public AgentToolCatalog(OperationDispatcher dispatcher, IElarionJsonSerialization json,
        IRpcMcpMetadataSource? metadata = null) {
        _dispatcher = dispatcher;
        _metadata = metadata;
        _json = json.Options;
    }

    /// <summary>Returns the tools of an agent, ordered by name.</summary>
    /// <param name="agent">The agent.</param>
    /// <returns>Its tools; empty when its selection chooses nothing.</returns>
    /// <exception cref="InvalidOperationException">Two chosen operations get the same tool name.</exception>
    public IReadOnlyList<AgentTool> For(AgentDefinition agent) {
        ArgumentNullException.ThrowIfNull(agent);
        return ToolsOf(agent).Listed;
    }

    /// <summary>
    /// The tool a former name of an operation gave (<c>[Operation(Aliases = …)]</c>), which no list shows: a session that
    /// began before the rename may still call it. <see langword="null"/> when <paramref name="toolName"/> is none.
    /// </summary>
    internal AgentTool? FindFormer(AgentDefinition agent, string toolName) {
        return ToolsOf(agent).Former.GetValueOrDefault(toolName);
    }

    private AgentTools ToolsOf(AgentDefinition agent) {
        return _byAgent.GetOrAdd(agent.Name, static (_, state) => state.Catalog.Build(state.Agent.Tools),
            (Catalog: this, Agent: agent));
    }

    private AgentTools Build(ToolSelection selection) {
        var former = new Dictionary<string, AgentTool>(StringComparer.Ordinal);
        if (selection.IsEmpty)
            return new AgentTools([], former);

        var tools = new List<AgentTool>();
        var names = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var route in _dispatcher.RoutesFor(OperationTransports.Agent).OrderBy(static r => r.Name, StringComparer.Ordinal)) {
            if (!selection.Chooses(route.Name, route.Client?.Module, route.Client?.Tags?.Keys))
                continue;

            var metadata = _metadata?.Get(route.Name);
            var toolName = metadata?.ToolName is { Length: > 0 } overridden ? overridden : route.Name.Replace('.', '_');
            if (!names.TryAdd(toolName, route.Name))
                throw new InvalidOperationException(
                    $"The agent tool name '{toolName}' is produced by both '{names[toolName]}' and '{route.Name}'; give one a " +
                    "[McpTool(ToolName = ...)], or leave one out of the agent's selection.");

            tools.Add(new AgentTool {
                Name = toolName,
                Operation = route.Name,
                Description = metadata?.Description ?? route.Name,
                InputSchema = RpcMcpInputSchema.Build(_json.GetTypeInfo(route.RequestType), metadata?.Parameters ?? []),
                IsQuery = typeof(IQuery).IsAssignableFrom(route.RequestType),
                IsPreviewable = typeof(IPreviewableRequest).IsAssignableFrom(route.RequestType),
                Decisions = route.Errors?.Where(static e => e.Decision is not null)
                    .ToDictionary(static e => e.Code, static e => e.Decision!, StringComparer.Ordinal)
                    ?? new Dictionary<string, DecisionContract>(StringComparer.Ordinal)
            });
        }

        // After the present names, so one of them wins over a former name of its own operation.
        foreach (var tool in tools)
            foreach (var alias in _dispatcher.TryGetRoute(tool.Operation, out var route) ? route.Aliases : []) {
                var toolName = alias.Replace('.', '_');
                if (names.TryAdd(toolName, tool.Operation))
                    former[toolName] = tool with { FormerOperation = alias };
                else if (names[toolName] != tool.Operation)
                    throw new InvalidOperationException(
                        $"The agent tool name '{toolName}' is produced by both '{names[toolName]}' and '{alias}', a former name of "
                        + $"'{tool.Operation}'; give one a [McpTool(ToolName = ...)], or remove the former name from its Aliases.");
            }

        return new AgentTools(tools, former);
    }

    private sealed record AgentTools(IReadOnlyList<AgentTool> Listed, IReadOnlyDictionary<string, AgentTool> Former);
}
