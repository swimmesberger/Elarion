using Elarion.Abstractions;
using Elarion.Agents.Independent;
using Elarion.JsonRpc.Mcp;
using Microsoft.Extensions.DependencyInjection;

namespace Elarion.Agents;

internal static class AgentsStartCheck {
    // A capability a composed module uses without a provider refuses the host (framework.instructions): the Agents module
    // needs a runtime, and an agent needs a model endpoint to talk to.
    public static string? Check(IServiceProvider services) {
        var options = services.GetRequiredService<AgentsOptions>();
        if (options.Agents.Count == 0 && options.Independent is null)
            return null;
        if (services.GetService<IAgentRuntime>() is null)
            return "The agents need an agent runtime: reference Elarion.Agents.Copilot, or register an IAgentRuntime.";
        if (options.ModelEndpoint.BaseUrl is null)
            return "The agents need a model endpoint: set AgentsOptions.ModelEndpoint.BaseUrl with UseAgents.";
        foreach (var agent in options.Agents.Values)
        foreach (var server in agent.McpTools.Keys)
            if (!options.McpServers.TryGetValue(server, out var mcp) || mcp.Url is null)
                return $"Agent '{agent.Name}' names the remote MCP server '{server}', which has no URL.";

        if (options.Independent is { } independent && CheckIndependent(services, independent) is { } mistake)
            return mistake;

        // A selection names what the composition declares (ADR-0234). A host composed by hand registers no tool table
        // and has nothing to check against.
        if (services.GetService<IRpcMcpMetadataSource>()?.Declarations is not { } declarations)
            return null;
        foreach (var agent in options.Agents.Values)
            if (agent.Tools.Check(declarations, OperationTransports.Agent, $"The tool selection of agent '{agent.Name}'") is { } refusal)
                return refusal;
        return options.Independent?.Tools.Check(declarations, OperationTransports.Agent, "The operations offered to independent agents");
    }

    // FR-009: what a host that turns independent agents on has to get right.
    private static string? CheckIndependent(IServiceProvider services, IndependentAgentsOptions independent) {
        if (independent.Mistakes.Count > 0) return string.Join(" ", independent.Mistakes);
        if (independent.Tools.IsEmpty)
            return "The independent agents are offered no operation: choose some with Module, Tag or Operations in IndependentAgents.";

        var catalog = services.GetRequiredService<AgentToolCatalog>();
        var own = catalog.For(new AgentDefinition { Name = AgentTaskRunner.DefinitionName, Tools = independent.Tools })
            .FirstOrDefault(static tool => tool.Operation.StartsWith("independentAgents.", StringComparison.Ordinal));
        return own is null
            ? null
            : $"The independent agents are offered '{own.Operation}', with which an agent could change itself: leave it out with Except.";
    }
}
